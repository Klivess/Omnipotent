using System.Collections.Concurrent;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Per-Steward media/artifact storage with the design doc's retention policy (§7): raw
    /// screenshots/clips live 48h, then degrade to their capture-time description — which is
    /// load-bearing, since it becomes the permanent record. Text events in the log are forever;
    /// this store only holds the referenced binaries.
    ///
    /// Layout: Demiurge/Artifacts/&lt;stewardID&gt;/&lt;artifactID&gt;.&lt;ext&gt; + &lt;stewardID&gt;.index.jsonl (records
    /// whose raw bytes are still kept; one record per line, a later line for the same artifact wins) +
    /// &lt;stewardID&gt;.degraded.jsonl (records retention has degraded to their description). A Save
    /// appends one line instead of rewriting the whole index, and the live index only ever holds the
    /// last 48h plus the pictures kept as results. A pre-2026-12 &lt;stewardID&gt;.index.json is migrated on first load and kept as .bak.
    /// </summary>
    public class StewardArtifactStore
    {
        public enum ArtifactLifecycleState { Captured, Validated, Rejected, Degraded }
        private readonly string root;
        private readonly Action<string> log;
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);
        // The live index per Steward, loaded once; each entry is only touched under that Steward's lock.
        private readonly ConcurrentDictionary<string, LiveIndex> loaded = new(StringComparer.Ordinal);

        private sealed class LiveIndex
        {
            public readonly List<ArtifactRecord> Records = new();
            /// <summary>Lines in the file, superseded ones included; retention compacts when it drifts.</summary>
            public int Lines;
        }

        public static readonly TimeSpan RawRetention = TimeSpan.FromHours(48);

        public class ArtifactRecord
        {
            public string ArtifactID { get; set; } = "";
            public string StewardID { get; set; } = "";
            public string ContentType { get; set; } = "application/octet-stream";
            public string FileName { get; set; } = "";
            /// <summary>Capture-time description — becomes the permanent record after the raw bytes expire.</summary>
            public string Description { get; set; } = "";
            public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
            /// <summary>True once the raw binary has been deleted by retention; only the description remains.</summary>
            public bool Degraded { get; set; }
            /// <summary>Shown to Klives as a result: retention never deletes its bytes.</summary>
            public bool Kept { get; set; }
            public ArtifactLifecycleState State { get; set; } = ArtifactLifecycleState.Captured;
            public long SizeBytes { get; set; }
            public string Sha256 { get; set; } = "";
            public string? WakeID { get; set; }
            public string? AgentID { get; set; }
            public string? ToolCallID { get; set; }
            public long? SourceEventSequence { get; set; }
            public string? SupersedesArtifactID { get; set; }
            public DateTime? ValidatedAt { get; set; }
            public string? ValidationSummary { get; set; }

            internal ArtifactRecord Copy() => (ArtifactRecord)MemberwiseClone();
        }

        public StewardArtifactStore(Action<string> log, string? rootOverride = null)
        {
            this.log = log ?? (_ => { });
            root = string.IsNullOrWhiteSpace(rootOverride)
                ? Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeDirectory), "Artifacts")
                : Path.GetFullPath(rootOverride);
            Directory.CreateDirectory(root);
        }

        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        private string StewardDir(string stewardID) => Path.Combine(root, stewardID);
        private string IndexPath(string stewardID) => Path.Combine(root, stewardID + ".index.jsonl");
        private string LegacyIndexPath(string stewardID) => Path.Combine(root, stewardID + ".index.json");
        private string DegradedPath(string stewardID) => Path.Combine(root, stewardID + ".degraded.jsonl");

        // The index alone is enough of a dependency for GetBytes too: a blob only disappears via the
        // retention sweep, which moves its record to the degraded file and saves the index in the same breath.
        private static string CacheKey(string stewardID) => "demiurge:artifacts:" + stewardID;
        private string BlobPath(ArtifactRecord a) => Path.Combine(StewardDir(a.StewardID), a.ArtifactID + ExtFor(a.ContentType));

        private static string ExtFor(string contentType) => contentType switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "video/mp4" => ".mp4",
            _ => ".bin",
        };

        /// <summary>Stores a binary with its capture-time description; returns the artifact ID.</summary>
        public ArtifactRecord Save(string stewardID, byte[] bytes, string contentType, string description, string fileName = "",
            string? sourceWakeID = null, string? agentID = null, string? toolCallID = null,
            long? sourceEventSequence = null, string? supersedesArtifactID = null)
        {
            ArgumentNullException.ThrowIfNull(bytes);
            var record = new ArtifactRecord
            {
                ArtifactID = Guid.NewGuid().ToString("N"),
                StewardID = stewardID,
                ContentType = contentType,
                FileName = fileName,
                Description = description ?? "",
                SizeBytes = bytes.LongLength,
                Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
                WakeID = sourceWakeID,
                AgentID = agentID,
                ToolCallID = toolCallID,
                SourceEventSequence = sourceEventSequence,
                SupersedesArtifactID = supersedesArtifactID,
            };
            lock (LockFor(stewardID))
            {
                Directory.CreateDirectory(StewardDir(stewardID));
                string blob = BlobPath(record);
                string tmp = blob + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tmp, bytes);
                    File.Move(tmp, blob, overwrite: false);
                    var index = LoadLocked(stewardID);
                    AppendLocked(stewardID, index, record);
                    index.Records.Add(record);
                }
                catch
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    try { if (File.Exists(blob)) File.Delete(blob); } catch { }
                    throw;
                }
            }
            return record.Copy();
        }

        public ArtifactRecord? Validate(string stewardID, string artifactID, bool valid, string summary)
        {
            lock (LockFor(stewardID))
            {
                var index = LoadLocked(stewardID);
                int at = index.Records.FindIndex(a => a.ArtifactID == artifactID);
                // A degraded record has no bytes left to hash, but the caller's verdict still stands.
                var record = at < 0 ? FindDegradedLocked(stewardID, artifactID) : index.Records[at].Copy();
                if (record == null) return null;
                if (!record.Degraded)
                {
                    string path = BlobPath(record);
                    if (!File.Exists(path)) valid = false;
                    else
                    {
                        using var stream = File.OpenRead(path);
                        string hash = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                        if (!string.Equals(hash, record.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            valid = false;
                            summary = $"Content hash mismatch. {summary}".Trim();
                        }
                    }
                }
                record.State = valid ? ArtifactLifecycleState.Validated : ArtifactLifecycleState.Rejected;
                record.ValidatedAt = DateTime.UtcNow;
                record.ValidationSummary = summary?.Trim();
                if (at < 0)
                {
                    AppendDegradedLocked(stewardID, new[] { record });
                    CacheDeps.Bump(CacheKey(stewardID)); // after the append — the write is now visible
                    return record;
                }
                AppendLocked(stewardID, index, record);
                index.Records[at] = record;
                return record.Copy();
            }
        }

        public ArtifactRecord? GetRecord(string stewardID, string artifactID)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Records.FirstOrDefault(a => a.ArtifactID == artifactID)?.Copy()
                    ?? FindDegradedLocked(stewardID, artifactID);
        }

        public const int MaxKeptPerSteward = 1000;

        /// <summary>Exempts one binary from retention for good. False when its bytes are already gone.</summary>
        public bool Keep(string stewardID, string artifactID)
        {
            if (string.IsNullOrWhiteSpace(artifactID)) return false;
            lock (LockFor(stewardID))
            {
                var index = LoadLocked(stewardID);
                int at = index.Records.FindIndex(a => a.ArtifactID == artifactID);
                if (at < 0 || !File.Exists(BlobPath(index.Records[at]))) return false;
                if (index.Records[at].Kept) return true;
                // Full: the oldest kept picture goes back to normal retention.
                if (index.Records.Count(a => a.Kept) >= MaxKeptPerSteward)
                {
                    int oldest = index.Records.FindIndex(a => a.Kept);
                    var released = index.Records[oldest].Copy();
                    released.Kept = false;
                    AppendLocked(stewardID, index, released);
                    index.Records[oldest] = released;
                }
                var record = index.Records[at].Copy();
                record.Kept = true;
                AppendLocked(stewardID, index, record);
                index.Records[at] = record;
                return true;
            }
        }

        /// <summary>Whether this is a picture that can still be loaded.</summary>
        public bool HasBytes(string stewardID, string artifactID)
        {
            lock (LockFor(stewardID))
            {
                var record = LoadLocked(stewardID).Records.FirstOrDefault(a => a.ArtifactID == artifactID);
                return record != null && IsImage(record) && File.Exists(BlobPath(record));
            }
        }

        /// <summary>The newest desktop screenshot still held (files carry a name), optionally one agent's and no older than a time.</summary>
        public ArtifactRecord? LatestScreenshot(string stewardID, string? agentID = null, DateTime? notBefore = null)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Records.AsEnumerable().Reverse()
                    .FirstOrDefault(a => IsImage(a) && string.IsNullOrEmpty(a.FileName) && a.State != ArtifactLifecycleState.Rejected
                        && (agentID == null || string.Equals(a.AgentID, agentID, StringComparison.OrdinalIgnoreCase))
                        && (notBefore == null || a.CapturedAt >= notBefore) && File.Exists(BlobPath(a)))?.Copy();
        }

        private static bool IsImage(ArtifactRecord a) => a.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

        /// <summary>Raw bytes, or null if unknown / already degraded past 48h.</summary>
        public byte[]? GetBytes(string stewardID, string artifactID)
        {
            ArtifactRecord? record;
            lock (LockFor(stewardID))
                record = LoadLocked(stewardID).Records.FirstOrDefault(a => a.ArtifactID == artifactID);
            if (record == null || record.Degraded) return null;
            string path = BlobPath(record);
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }

        public List<ArtifactRecord> List(string stewardID)
        {
            lock (LockFor(stewardID))
            {
                var live = LoadLocked(stewardID).Records;
                var liveIDs = live.Select(a => a.ArtifactID).ToHashSet(StringComparer.Ordinal);
                return ReadDegradedLocked(stewardID).Where(a => !liveIDs.Contains(a.ArtifactID))
                    .Concat(live.Select(a => a.Copy()))
                    .OrderBy(a => a.CapturedAt)
                    .ToList();
            }
        }

        /// <summary>
        /// Retention sweep: deletes raw binaries older than 48h, except kept ones, and moves their records, marked Degraded,
        /// to the degraded file. The capture-time description stays — the timeline's drill-down degrades
        /// gracefully instead of 404ing (§11's accepted trade-off: no video ground truth past 48h). A blob
        /// that cannot be deleted now (served, or held by AV) keeps its live record for the next sweep.
        /// </summary>
        public int RunRetentionSweep()
        {
            int degraded = 0;
            if (!Directory.Exists(root)) return 0;
            var stewardIDs = new[] { ".index.jsonl", ".index.json" }
                .SelectMany(suffix => Directory.EnumerateFiles(root, "*" + suffix)
                    .Select(Path.GetFileName)
                    .Where(f => f!.EndsWith(suffix, StringComparison.Ordinal))
                    .Select(f => f![..^suffix.Length]))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (string stewardID in stewardIDs)
            {
                lock (LockFor(stewardID))
                {
                    LiveIndex index;
                    try { index = LoadLocked(stewardID); }
                    catch (Exception ex)
                    {
                        log($"Artifact retention: index for {stewardID} unreadable ({ex.Message}); skipped this sweep.");
                        continue;
                    }
                    var expired = new List<ArtifactRecord>();
                    foreach (var a in index.Records.Where(a => !a.Kept && DateTime.UtcNow - a.CapturedAt > RawRetention))
                    {
                        try
                        {
                            string blob = BlobPath(a);
                            if (File.Exists(blob)) File.Delete(blob);
                        }
                        catch (Exception ex)
                        {
                            log($"Artifact retention: could not delete {a.ArtifactID} for {stewardID} ({ex.Message}); retrying next sweep.");
                            continue;
                        }
                        var gone = a.Copy();
                        gone.Degraded = true;
                        gone.State = ArtifactLifecycleState.Degraded;
                        expired.Add(gone);
                    }
                    if (expired.Count == 0 && index.Lines <= index.Records.Count * 2 + 64) continue;

                    try
                    {
                        // Degraded file first: if the index rewrite then fails, the record is in both and
                        // the next sweep finishes the move; it is never in neither.
                        if (expired.Count > 0) AppendDegradedLocked(stewardID, expired);
                        var expiredIDs = expired.Select(a => a.ArtifactID).ToHashSet(StringComparer.Ordinal);
                        var keep = index.Records.Where(a => !expiredIDs.Contains(a.ArtifactID)).ToList();
                        WriteIndexLocked(stewardID, keep);
                        index.Records.Clear();
                        index.Records.AddRange(keep);
                        index.Lines = keep.Count;
                        degraded += expired.Count;
                    }
                    catch (Exception ex)
                    {
                        log($"Artifact retention: could not save the index for {stewardID} ({ex.Message}); retrying next sweep.");
                    }
                }
            }
            if (degraded > 0) log($"Artifact retention: degraded {degraded} raw binaries to descriptions.");
            return degraded;
        }

        /// <summary>
        /// The live index, read from disk once. Only a missing file is an empty index: a file that cannot
        /// be read throws (after a short retry for a passing lock), so nothing is ever written over it.
        /// A line that does not parse is skipped, and the file is copied aside first so compaction cannot
        /// lose it.
        /// </summary>
        private LiveIndex LoadLocked(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey(stewardID)); // before the read, per the never-stale contract
            if (loaded.TryGetValue(stewardID, out var cached)) return cached;

            var index = new LiveIndex();
            string path = IndexPath(stewardID);
            string legacy = LegacyIndexPath(stewardID);
            string? text = ReadWithRetry(path);
            if (text != null)
            {
                var byID = new Dictionary<string, int>(StringComparer.Ordinal);
                int bad = 0;
                foreach (string line in text.Split('\n'))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    index.Lines++;
                    ArtifactRecord? record;
                    try { record = JsonConvert.DeserializeObject<ArtifactRecord>(line); }
                    catch (JsonException) { bad++; continue; }
                    if (record == null || string.IsNullOrEmpty(record.ArtifactID)) { bad++; continue; }
                    if (byID.TryGetValue(record.ArtifactID, out int at)) index.Records[at] = record;
                    else { byID[record.ArtifactID] = index.Records.Count; index.Records.Add(record); }
                }
                if (bad > 0)
                {
                    string aside = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                    File.Copy(path, aside, overwrite: true);
                    log($"Artifact index for {stewardID}: {bad} line(s) did not parse; kept a copy as {Path.GetFileName(aside)}.");
                }
                // A torn final append would otherwise glue itself to the next record.
                if (text.Length > 0 && !text.EndsWith('\n')) File.AppendAllText(path, "\n");
            }
            else if (ReadWithRetry(legacy) is string legacyText)
            {
                List<ArtifactRecord> all;
                try { all = JsonConvert.DeserializeObject<List<ArtifactRecord>>(legacyText) ?? new(); }
                catch (JsonException ex)
                {
                    // Never start over on top of it: the old index is set aside whole, so its records stay
                    // recoverable, and the new file starts empty beside it.
                    string aside = legacy + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                    File.Move(legacy, aside, overwrite: true);
                    log($"Artifact index for {stewardID} does not parse ({ex.Message}); kept it as {Path.GetFileName(aside)}.");
                    all = new();
                }
                var degradedRecords = all.Where(a => a.Degraded).ToList();
                if (degradedRecords.Count > 0) AppendDegradedLocked(stewardID, degradedRecords);
                index.Records.AddRange(all.Where(a => !a.Degraded));
                index.Lines = index.Records.Count;
                WriteIndexLocked(stewardID, index.Records);
                if (File.Exists(legacy)) File.Move(legacy, legacy + ".bak", overwrite: true);
            }
            loaded[stewardID] = index;
            return index;
        }

        /// <summary>File text, or null when the file does not exist. Throws when it exists but stays unreadable.</summary>
        private static string? ReadWithRetry(string path)
        {
            for (int attempt = 1; ; attempt++)
            {
                if (!File.Exists(path)) return null;
                try { return File.ReadAllText(path); }
                catch (FileNotFoundException) { return null; }
                catch (Exception) when (attempt < 3) { Thread.Sleep(100 * attempt); }
            }
        }

        /// <summary>Records retention has degraded, oldest first; the last line for an artifact wins.</summary>
        private List<ArtifactRecord> ReadDegradedLocked(string stewardID)
        {
            string? text = ReadWithRetry(DegradedPath(stewardID));
            if (text == null) return new();
            var byID = new Dictionary<string, ArtifactRecord>(StringComparer.Ordinal);
            foreach (string line in text.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    var record = JsonConvert.DeserializeObject<ArtifactRecord>(line);
                    if (record != null && !string.IsNullOrEmpty(record.ArtifactID)) byID[record.ArtifactID] = record;
                }
                catch (JsonException) { }
            }
            return byID.Values.ToList();
        }

        /// <summary>The last degraded record for one artifact. Only lines that hold the ID are parsed: the
        /// file keeps every artifact the Steward ever had.</summary>
        private ArtifactRecord? FindDegradedLocked(string stewardID, string artifactID)
        {
            // Letters and digits appear in JSON as they are; any other ID could be stored escaped.
            if (string.IsNullOrEmpty(artifactID) || !artifactID.All(char.IsAsciiLetterOrDigit))
                return ReadDegradedLocked(stewardID).FirstOrDefault(a => a.ArtifactID == artifactID);
            string? text = ReadWithRetry(DegradedPath(stewardID));
            if (text == null) return null;
            ArtifactRecord? found = null;
            int at = text.IndexOf(artifactID, StringComparison.Ordinal);
            while (at >= 0)
            {
                int start = text.LastIndexOf('\n', at) + 1;
                int end = text.IndexOf('\n', at);
                if (end < 0) end = text.Length;
                try
                {
                    var record = JsonConvert.DeserializeObject<ArtifactRecord>(text[start..end]);
                    if (record?.ArtifactID == artifactID) found = record;
                }
                catch (JsonException) { }
                at = text.IndexOf(artifactID, end, StringComparison.Ordinal);
            }
            return found;
        }

        private void AppendDegradedLocked(string stewardID, IEnumerable<ArtifactRecord> records) =>
            // The leading newline keeps a torn earlier append from swallowing the first record; readers skip blanks.
            File.AppendAllText(DegradedPath(stewardID),
                "\n" + string.Concat(records.Select(a => JsonConvert.SerializeObject(a) + "\n")));

        private void AppendLocked(string stewardID, LiveIndex index, ArtifactRecord record)
        {
            File.AppendAllText(IndexPath(stewardID), JsonConvert.SerializeObject(record) + "\n");
            index.Lines++;
            CacheDeps.Bump(CacheKey(stewardID)); // after the append — the write is now visible
        }

        private void WriteIndexLocked(string stewardID, List<ArtifactRecord> records)
        {
            string path = IndexPath(stewardID);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, string.Concat(records.Select(a => JsonConvert.SerializeObject(a) + "\n")));
            File.Move(tmp, path, overwrite: true);
            CacheDeps.Bump(CacheKey(stewardID)); // after the move — the write is now visible
        }
    }
}
