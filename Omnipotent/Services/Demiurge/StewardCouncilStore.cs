using System.Collections.Concurrent;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>Lifecycle of a convened council.</summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public enum CouncilStatus { Running, Completed, Partial, Failed, Cancelled }

        /// <summary>Decision semantics are advisory: councils surface evidence and recommendations, never veto a Steward.</summary>
        [JsonConverter(typeof(StringEnumConverter))]
        public enum CouncilRecommendationClass
        {
            Unclassified,
            Proceed,
            ProceedWithConditions,
            NeedsUserDecision,
            // Retained solely so historical council transcripts deserialize. New verdicts are
            // normalized to NeedsUserDecision because a council has no veto authority.
            [Obsolete("Historical persistence value only; councils cannot block Stewards.")]
            HardPolicyBlock,
        }

    /// <summary>One panelist turn (or the Chair's synthesis) in a council deliberation.</summary>
    public class CouncilStatement
    {
        /// <summary>Panelist role ("Strategist", "Skeptic", …) or "Chair".</summary>
        public string Role { get; set; } = "";
        /// <summary>1 = opening, 2 = rebuttal, 3 = chair synthesis.</summary>
        public int Round { get; set; }
        public string Text { get; set; } = "";
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
        public long PromptTokens { get; set; }
        public long CompletionTokens { get; set; }
        public double CostUsd { get; set; }
    }

    /// <summary>
    /// One adversarial council: a panel of role-played LLM seats the Commander convenes for a
    /// high-stakes decision (grand-plan drafting, strategy pivots, big spends, surprising events).
    /// Panelists deliberate over the Commander-supplied briefing ONLY; a Chair synthesizes a
    /// verdict that becomes the tool result. Full transcript lives here (event payloads are
    /// truncated to 32 KB, so they carry only excerpts).
    /// </summary>
    public class CouncilSession
    {
        public string CouncilID { get; set; } = "";
        public string StewardID { get; set; } = "";
        /// <summary>The Commander wake that raised this council; null if raised outside a wake.</summary>
        public string? WakeID { get; set; }
        /// <summary>"commander" (future: "klives").</summary>
        public string ConvenedBy { get; set; } = "commander";
        /// <summary>Free-text intent: "planning" | "decision" | "event".</summary>
        public string Purpose { get; set; } = "decision";
        public string Topic { get; set; } = "";
        public string Briefing { get; set; } = "";
        /// <summary>Stable hash of the normalized topic + briefing. It lets the store reuse an
        /// identical deliberation within the same wake before another set of model calls is spent.</summary>
        public string InputFingerprint { get; set; } = "";
        /// <summary>"routine" | "elevated" | "critical".</summary>
        public string Urgency { get; set; } = "routine";
        /// <summary>The panelist roles (excludes the always-present Chair).</summary>
        public List<string> Roles { get; set; } = new();
        public string Model { get; set; } = "";
        public CouncilStatus Status { get; set; } = CouncilStatus.Running;
        public List<CouncilStatement> Statements { get; set; } = new();
        /// <summary>The Chair's synthesis, verbatim — the product returned to the Commander.</summary>
        public string? VerdictText { get; set; }
        public CouncilRecommendationClass RecommendationClass { get; set; } = CouncilRecommendationClass.Unclassified;
        public double TotalCostUsd { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? CompletedAt { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>
    /// Storage for a Steward's councils — one file per Steward, per-Steward lock, atomic tmp+move
    /// writes. Sessions are trimmed to a cap so a council-happy Steward can't grow the file unbounded.
    /// The parsed list is kept in memory and re-read only when the file changes on disk, because the
    /// runner rewrites it after every statement. A file that does not load is never written over: a
    /// readable subset is recovered after the original is copied aside, and an unreadable file refuses
    /// writes until it loads again.
    ///
    /// Layout: Demiurge/Councils/&lt;stewardID&gt;.councils.json
    /// </summary>
    public class StewardCouncilStore
    {
        public const int MaxSessionsPerSteward = 200;

        private readonly Action<string> log;
        private readonly string dir;
        private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, CachedFile> cache = new(StringComparer.Ordinal);

        /// <summary>The parsed sessions plus the file stamp they were read from. Sessions in the list
        /// are the store's own copies and are never mutated after they are cached.</summary>
        private sealed record CachedFile(List<CouncilSession> Sessions, DateTime WriteTimeUtc, long Length);

        /// <summary>A council still marked Running that was created before this process started was
        /// cut off by a restart: no runner will ever finish it.</summary>
        private static readonly DateTime ProcessStartedUtc = ReadProcessStart();

        public StewardCouncilStore(Action<string> log)
        {
            this.log = log ?? (_ => { });
            dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeCouncilsDirectory);
            Directory.CreateDirectory(dir);
        }

        private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
        private string PathFor(string stewardID) => Path.Combine(dir, stewardID + ".councils.json");

        // Noted/bumped at the load and save chokepoints so every read shape (List, Get, CountToday,
        // CountForWake) participates and no new one can forget.
        private static string CacheKey(string stewardID) => "demiurge:councils:" + stewardID;

        /// <summary>Persists a new session (assigns a CouncilID if unset). Returns a clone.</summary>
        public CouncilSession Create(CouncilSession session)
        {
            NormalizeLegacyRecommendation(session);
            if (string.IsNullOrWhiteSpace(session.CouncilID)) session.CouncilID = Guid.NewGuid().ToString("N");
            lock (LockFor(session.StewardID))
            {
                var all = new List<CouncilSession>(LoadForWriteLocked(session.StewardID));
                all.RemoveAll(s => s.CouncilID == session.CouncilID);
                all.Add(Clone(session));
                TrimLocked(all);
                SaveLocked(session.StewardID, all);
                return Clone(session);
            }
        }

        /// <summary>
        /// Atomically applies duplicate/wake/day guardrails and persists a new running session.
        /// Keeping the checks and append under one Steward lock prevents overlapping wakes from
        /// both observing spare capacity and overspending it.
        /// </summary>
        public CouncilSession? TryCreateWithGuards(CouncilSession session, int maxPerWake, int maxPerDay,
            out string? reason)
        {
            NormalizeLegacyRecommendation(session);
            reason = null;
            lock (LockFor(session.StewardID))
            {
                List<CouncilSession> all;
                try { all = new List<CouncilSession>(LoadForWriteLocked(session.StewardID)); }
                catch (CouncilStoreUnavailableException ex)
                {
                    reason = ex.Message;
                    return null;
                }
                DateTime now = DateTime.UtcNow;
                if (!string.IsNullOrWhiteSpace(session.InputFingerprint))
                {
                    var duplicate = all.OrderByDescending(s => s.CreatedAt).FirstOrDefault(s =>
                        string.Equals(s.InputFingerprint, session.InputFingerprint, StringComparison.Ordinal)
                        && s.CreatedAt >= now.AddHours(-24)
                        && (s.Status == CouncilStatus.Running
                            || string.Equals(s.WakeID, session.WakeID, StringComparison.Ordinal)
                            && s.Status is CouncilStatus.Completed or CouncilStatus.Partial));
                    if (duplicate != null)
                    {
                        reason = duplicate.Status == CouncilStatus.Running
                            ? $"A matching council is already running (council {duplicate.CouncilID}). Use its result when it finishes."
                            : $"This wake already convened a matching council (council {duplicate.CouncilID}). Use its advisory verdict before spending on another.";
                        return null;
                    }
                }
                if (maxPerWake > 0 && !string.IsNullOrEmpty(session.WakeID)
                    && all.Count(s => s.WakeID == session.WakeID) >= maxPerWake)
                {
                    reason = $"Council limit for this wake reached ({maxPerWake}). Continue with the advisory verdicts already available, or try again next wake.";
                    return null;
                }
                if (maxPerDay > 0 && all.Count(s => s.CreatedAt >= now.Date) >= maxPerDay)
                {
                    reason = $"Daily council limit reached ({maxPerDay}). Councils cost real tokens; continue with the evidence already available, or try again tomorrow.";
                    return null;
                }

                if (string.IsNullOrWhiteSpace(session.CouncilID)) session.CouncilID = Guid.NewGuid().ToString("N");
                all.RemoveAll(s => s.CouncilID == session.CouncilID);
                all.Add(Clone(session));
                TrimLocked(all);
                SaveLocked(session.StewardID, all);
                return Clone(session);
            }
        }

        /// <summary>Overwrites the stored session with the same CouncilID (progress/verdict updates).
        /// When the file cannot be read the update is skipped and logged rather than thrown, so a
        /// running council still returns its verdict; the stored file is left untouched.</summary>
        public void Update(CouncilSession session)
        {
            NormalizeLegacyRecommendation(session);
            lock (LockFor(session.StewardID))
            {
                List<CouncilSession> all;
                try { all = new List<CouncilSession>(LoadForWriteLocked(session.StewardID)); }
                catch (CouncilStoreUnavailableException ex)
                {
                    log($"StewardCouncilStore: council {session.CouncilID} not saved: {ex.Message}");
                    return;
                }
                all.RemoveAll(s => s.CouncilID == session.CouncilID);
                all.Add(Clone(session));
                TrimLocked(all);
                SaveLocked(session.StewardID, all);
            }
        }

        public List<CouncilSession> List(string stewardID)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).OrderByDescending(s => s.CreatedAt).Select(Clone).ToList();
        }

        /// <summary>Analytics only reads the result. LoadLocked already creates a detached object
        /// graph, so cloning every transcript through JSON a second time is redundant hot-path work.</summary>
        internal List<CouncilSession> ListForAnalytics(string stewardID)
        {
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).OrderByDescending(s => s.CreatedAt).ToList();
        }

        public CouncilSession? Get(string stewardID, string councilID)
        {
            lock (LockFor(stewardID))
            {
                var s = LoadLocked(stewardID).FirstOrDefault(x => x.CouncilID == councilID);
                return s == null ? null : Clone(s);
            }
        }

        /// <summary>Councils created since UTC midnight — the per-day cap check.</summary>
        public int CountToday(string stewardID)
        {
            var since = DateTime.UtcNow.Date;
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Count(s => s.CreatedAt >= since);
        }

        /// <summary>Councils raised within one Commander wake — the per-wake cap check.</summary>
        public int CountForWake(string stewardID, string? wakeID)
        {
            if (string.IsNullOrEmpty(wakeID)) return 0;
            lock (LockFor(stewardID))
                return LoadLocked(stewardID).Count(s => s.WakeID == wakeID);
        }

        // ── internals ──

        private static void TrimLocked(List<CouncilSession> all)
        {
            if (all.Count <= MaxSessionsPerSteward) return;
            var keep = all.OrderByDescending(s => s.CreatedAt).Take(MaxSessionsPerSteward).ToList();
            all.Clear();
            all.AddRange(keep);
        }

        private static CouncilSession Clone(CouncilSession s)
        {
            var clone = JsonConvert.DeserializeObject<CouncilSession>(JsonConvert.SerializeObject(s))!;
            NormalizeLegacyRecommendation(clone);
            return clone;
        }

        /// <summary>Read paths: the cached sessions, or an empty list (not cached) while the file
        /// cannot be read. Callers must not mutate the returned list or its sessions.</summary>
        private List<CouncilSession> LoadLocked(string stewardID)
        {
            try { return LoadForWriteLocked(stewardID); }
            catch (CouncilStoreUnavailableException) { return new(); }
        }

        /// <summary>Write paths: the cached sessions, re-read when the file's stamp changed. Throws
        /// <see cref="CouncilStoreUnavailableException"/> instead of returning a list that a save
        /// would then write over the stored transcripts.</summary>
        private List<CouncilSession> LoadForWriteLocked(string stewardID)
        {
            CacheDeps.NoteRead(CacheKey(stewardID)); // before the read, per the never-stale contract
            string path = PathFor(stewardID);
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                cache.TryRemove(stewardID, out _);
                return new();
            }
            if (cache.TryGetValue(stewardID, out var cached)
                && cached.WriteTimeUtc == info.LastWriteTimeUtc && cached.Length == info.Length)
                return cached.Sessions;

            string json;
            try { json = ReadWithRetry(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"StewardCouncilStore: could not read {path} ({ex.Message}); councils for this Steward are not saved until it reads.");
                throw new CouncilStoreUnavailableException($"The council record for this Steward could not be read ({ex.Message}). Try again shortly.");
            }

            var sessions = ParseSessions(json, out bool damaged);
            if (damaged)
            {
                // Keep the original bytes before anything is saved over them.
                string aside = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss") + "-" + Guid.NewGuid().ToString("N")[..6];
                try { File.Copy(path, aside, overwrite: false); }
                catch (Exception ex)
                {
                    log($"StewardCouncilStore: {path} is damaged and could not be copied aside ({ex.Message}); refusing writes.");
                    throw new CouncilStoreUnavailableException("The council record for this Steward is damaged and could not be backed up, so it is not being changed.");
                }
                log($"StewardCouncilStore: {path} was damaged; recovered {sessions.Count} council(s), original kept at {aside}.");
            }

            bool interrupted = false;
            foreach (var s in sessions)
            {
                NormalizeLegacyRecommendation(s);
                if (s.Status == CouncilStatus.Running && s.CreatedAt < ProcessStartedUtc)
                {
                    s.Status = CouncilStatus.Failed;
                    s.Error = "Interrupted: the server restarted before this council finished.";
                    s.CompletedAt ??= DateTime.UtcNow;
                    interrupted = true;
                }
            }

            if (interrupted || damaged)
            {
                try
                {
                    SaveLocked(stewardID, sessions);
                    return sessions;
                }
                catch (Exception ex)
                {
                    // The original is already copied aside (when damaged); the next save writes the
                    // repaired list.
                    log($"StewardCouncilStore: could not save repaired {path} ({ex.Message}).");
                }
            }
            cache[stewardID] = new CachedFile(sessions, info.LastWriteTimeUtc, info.Length);
            return sessions;
        }

        /// <summary>Parses the stored list one record at a time, so one record that no longer
        /// deserializes (or a cut-off tail) loses only itself.</summary>
        private static List<CouncilSession> ParseSessions(string json, out bool damaged)
        {
            damaged = false;
            try { return JsonConvert.DeserializeObject<List<CouncilSession>>(json) ?? new(); }
            catch (Exception) { damaged = true; }

            var recovered = new List<CouncilSession>();
            try
            {
                using var reader = new JsonTextReader(new StringReader(json));
                if (!reader.Read() || reader.TokenType != JsonToken.StartArray) return recovered;
                var serializer = JsonSerializer.CreateDefault();
                while (reader.Read() && reader.TokenType != JsonToken.EndArray)
                {
                    if (reader.TokenType != JsonToken.StartObject) { reader.Skip(); continue; }
                    var record = Newtonsoft.Json.Linq.JObject.Load(reader);
                    try
                    {
                        var session = record.ToObject<CouncilSession>(serializer);
                        if (session != null) recovered.Add(session);
                    }
                    catch (Exception) { /* this record only */ }
                }
            }
            catch (Exception) { /* truncated: keep what parsed before the cut */ }
            return recovered;
        }

        /// <summary>A scanner or backup may hold the file for a moment, as the save path also allows for.</summary>
        private static string ReadWithRetry(string path)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { return File.ReadAllText(path); }
                catch (Exception ex) when (attempt < 5 && (ex is IOException || ex is UnauthorizedAccessException))
                {
                    Thread.Sleep(15 * (attempt + 1));
                }
            }
        }

        private static DateTime ReadProcessStart()
        {
            try { return System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime(); }
            catch { return DateTime.UtcNow; }
        }

        private static void NormalizeLegacyRecommendation(CouncilSession session)
        {
#pragma warning disable CS0618 // Historical persisted value is deliberately normalized on read.
            if (session.RecommendationClass == CouncilRecommendationClass.HardPolicyBlock)
                session.RecommendationClass = CouncilRecommendationClass.NeedsUserDecision;
#pragma warning restore CS0618
        }

        private void SaveLocked(string stewardID, List<CouncilSession> all)
        {
            string path = PathFor(stewardID);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(all, Formatting.Indented));
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    try { File.Move(tmp, path, overwrite: true); break; }
                    catch (Exception ex) when (attempt < 5 &&
                        (ex is IOException || ex is UnauthorizedAccessException))
                    {
                        Thread.Sleep(15 * (attempt + 1));
                    }
                }
            }
            catch
            {
                try { File.Delete(tmp); } catch { }
                throw;
            }
            var info = new FileInfo(path);
            cache[stewardID] = new CachedFile(all, info.LastWriteTimeUtc, info.Length);
            CacheDeps.Bump(CacheKey(stewardID)); // after the move — the write is now visible
        }
    }

    /// <summary>The council file exists but cannot be read right now; nothing is written over it.</summary>
    public sealed class CouncilStoreUnavailableException : Exception
    {
        public CouncilStoreUnavailableException(string message) : base(message) { }
    }
}
