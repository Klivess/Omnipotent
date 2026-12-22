using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Deduction
{
    /// <summary>
    /// Deduction Engine stage 1: reads every conversation involving Tracked persons in
    /// overlapping ~40-message windows and extracts facts, name usages, Q&amp;A pairs,
    /// entity mentions, relationship signals and temporal references via free-tier LLM
    /// calls. Fully incremental: a per-conversation watermark means only new messages
    /// are processed after the first historical pass. It moves with each finished window, in the
    /// same transaction as that window's rows, and never past a failed one, which the next pass
    /// tries again. A local density pre-filter spends
    /// the LLM budget on information-rich windows; meme/link-only stretches are skipped.
    /// Raw window outputs persist in extraction_results so stage 2 (knowledge graph)
    /// can be replayed without re-calling the LLM. Stimulus→reply pairs are harvested
    /// deterministically for replica training.
    /// </summary>
    public class ExtractionJob
    {
        private const int WindowSize = 40;
        private const int WindowOverlap = 10;
        private const int MinPartialWindow = 15;
        private const int DensityThreshold = 6;
        // A window that failed this many times while the model was working is given up on, so it
        // cannot hold its conversation back for good.
        internal const int MaxWindowAttempts = 3;
        // This many calls in a row without a reply means the model is down: the pass stops.
        internal const int SilentCallsBeforeStop = 5;
        private static readonly TimeSpan IdleFlushAge = TimeSpan.FromDays(3);
        private static readonly TimeSpan StimulusAdjacency = TimeSpan.FromMinutes(3);

        private readonly Omniscience service;
        private readonly OmniscienceDb db;
        private readonly SemaphoreSlim passLock = new(1, 1);

        public DateTime? LastPassAt { get; private set; }
        public string LastPassSummary { get; private set; } = "never run";

        public ExtractionJob(Omniscience service, OmniscienceDb db)
        {
            this.service = service;
            this.db = db;
        }

        /// <summary>
        /// One extraction pass: walks tracked conversations, spends up to the configured
        /// LLM-call budget, returns a summary. Safe to call nightly + on demand.
        /// </summary>
        public async Task<string> RunPassAsync(CancellationToken ct)
        {
            if (!await passLock.WaitAsync(0, ct)) return "extraction already running";
            try
            {
                int budget = Math.Clamp(await service.GetIntOmniSetting("OmniscienceExtractionNightlyCalls", 150), 1, 5000);
                LastPassSummary = await RunPassAsync(budget, AskModelAsync,
                    (ex, what) => _ = service.ServiceLogError(ex, "[Omniscience] " + what), ct);
                LastPassAt = DateTime.UtcNow;
                await service.ServiceLog($"[Omniscience] Extraction pass: {LastPassSummary}");
                return LastPassSummary;
            }
            finally { passLock.Release(); }
        }

        /// <summary>Asks the extraction model for one window. Null when no KliveLLM service is running.</summary>
        internal delegate Task<KliveLLM.KliveLLM.KliveLLMResponse?> AskModel(string prompt);

        private async Task<KliveLLM.KliveLLM.KliveLLMResponse?> AskModelAsync(string prompt)
        {
            var llms = await service.GetServicesByType<KliveLLM.KliveLLM>();
            if (llms == null || llms.Length == 0) return null;
            return await OmniscienceLlm.AskAsync((KliveLLM.KliveLLM)llms[0], prompt, ExtractionPromptBuilder.SystemPrompt, useFreeModel: true);
        }

        private enum WindowOutcome
        {
            Extracted,
            /// <summary>The model replied, but the reply could not be used.</summary>
            Unusable,
            /// <summary>No reply, because of this window or because the model is down: later calls tell which.</summary>
            NoReply,
            /// <summary>No reply, for a reason that has nothing to do with the window (rate limit, no credit, paused).</summary>
            Unavailable,
            NoModel,
        }

        internal async Task<string> RunPassAsync(int budget, AskModel ask, Action<Exception, string> logError, CancellationToken ct)
        {
            int callsUsed = 0, windowsExtracted = 0, windowsSkipped = 0, windowsFailed = 0, windowsGivenUp = 0, pairsHarvested = 0, convsTouched = 0;
            int silentCalls = 0; // calls in a row that got no reply
            bool modelReplied = false; // at least once in this pass
            var undecided = new List<string>(); // NoReply records waiting to see whether the model is up
            string? stopped = null;

            var (untried, retries) = LoadTrackedConversations();
            while (callsUsed < budget && stopped == null)
            {
                ct.ThrowIfCancellationRequested();
                // A window that got no result before is only tried right after a reply. Windows that never
                // get one would otherwise end up next to each other and stop every pass at the same place.
                bool retry = untried.Count == 0 || (modelReplied && silentCalls == 0 && retries.Count > 0);
                if (!(retry ? retries : untried).TryDequeue(out var convId)) break;

                var fresh = LoadFreshMessages(convId);
                if (fresh.Count == 0) continue;
                convsTouched++;

                pairsHarvested += await HarvestStimulusReplyPairsAsync(convId, fresh, ct);

                var (label, participants) = BuildContext(convId, fresh);
                bool idle = DateTime.UtcNow - fresh[^1].SentAt > IdleFlushAge;

                int index = 0;
                int done = 0; // messages of fresh that a finished window covers
                bool caughtUp = false;
                while (done < fresh.Count && callsUsed < budget)
                {
                    ct.ThrowIfCancellationRequested();
                    int remaining = fresh.Count - index;
                    if (remaining < WindowSize && !(idle || remaining >= MinPartialWindow))
                    {
                        caughtUp = true;
                        break; // wait for more messages before forming a runt window
                    }

                    var window = TakeWindow(fresh, index);
                    NumberWindow(window);

                    if (DensityScore(window) < DensityThreshold)
                    {
                        await FinishWindowAsync(convId, window, "skipped_low_density", null, null, ct);
                        windowsSkipped++;
                    }
                    else if (CountFailures(convId, fresh[done].SentAt) >= MaxWindowAttempts)
                    {
                        await InTransactionAsync((conn, tx) => SaveCursor(conn, tx, convId, EndOf(window)), ct);
                        windowsGivenUp++;
                    }
                    else
                    {
                        var (outcome, extraction, error, reply) = await ExtractWindowAsync(ask, label, participants, window, logError);
                        if (outcome == WindowOutcome.NoModel) { stopped = "no KliveLLM service"; break; }
                        callsUsed++;

                        if (outcome is WindowOutcome.Extracted or WindowOutcome.Unusable)
                        {
                            // The model is up, so the calls it left unanswered were about their windows.
                            silentCalls = 0;
                            modelReplied = true;
                            await CountAsFailuresAsync(undecided, ct);
                            undecided.Clear();
                        }
                        else if (++silentCalls >= SilentCallsBeforeStop)
                            stopped = $"{silentCalls} calls in a row got no reply, last: {error}";

                        if (outcome == WindowOutcome.Extracted)
                        {
                            try
                            {
                                await FinishWindowAsync(convId, window, "ok", null, extraction, ct);
                                windowsExtracted++;
                            }
                            catch (Exception ex) when (ex is not (OperationCanceledException or SqliteException))
                            {
                                logError(ex, $"Extraction reply could not be stored for conversation {convId}");
                                (outcome, error, reply) = (WindowOutcome.Unusable, "not stored: " + ex.Message, extraction!.Payload.ToString(Newtonsoft.Json.Formatting.None));
                            }
                        }

                        if (outcome != WindowOutcome.Extracted)
                        {
                            // The watermark stays before this window, so the next pass starts at it.
                            windowsFailed++;
                            string id = await RecordFailureAsync(convId, window, outcome == WindowOutcome.Unusable ? "failed" : "unavailable", error, reply, ct);
                            if (outcome == WindowOutcome.NoReply) undecided.Add(id);
                            break;
                        }
                    }

                    done = index + window.Count;
                    index += window.Count >= WindowSize ? window.Count - WindowOverlap : window.Count;
                }

                if (done > 0 && (caughtUp || done >= fresh.Count)) await ClearPriorityAsync(convId, ct);
            }

            // The model answered others in this pass, so these tries count, also when the pass stopped
            // early: a window that never gets a reply must reach its last try. A pass without any reply
            // may be an outage and counts nothing.
            if (modelReplied) await CountAsFailuresAsync(undecided, ct);

            return $"{convsTouched} conversations, {windowsExtracted} windows extracted, {windowsSkipped} low-density skipped, {callsUsed}/{budget} LLM calls, {pairsHarvested} stimulus pairs"
                + (windowsFailed > 0 ? $", {windowsFailed} windows failed and will be tried again" : "")
                + (windowsGivenUp > 0 ? $", {windowsGivenUp} windows given up after {MaxWindowAttempts} tries" : "")
                + (stopped != null ? $"; stopped early: {stopped}" : "");
        }

        // The watermark is a time, so a window never ends between messages sent at the same one
        // (imports can be accurate to the minute only). Bounded, in case a whole import shares one.
        private static List<WindowMessage> TakeWindow(List<WindowMessage> fresh, int index)
        {
            int end = Math.Min(index + WindowSize, fresh.Count);
            int limit = Math.Min(end + WindowSize, fresh.Count);
            while (end < limit && fresh[end].SentAt == fresh[end - 1].SentAt) end++;
            return fresh.GetRange(index, end - index);
        }

        private static long EndOf(List<WindowMessage> window) => new DateTimeOffset(window[^1].SentAt).ToUnixTimeMilliseconds();

        // ── Conversation + message loading ──

        /// <summary>Tracked conversations in reading order. Retries are those whose next window was tried before without a result.</summary>
        private (Queue<string> Untried, Queue<string> Retries) LoadTrackedConversations()
        {
            var (untried, retries) = (new Queue<string>(), new Queue<string>());
            using var conn = db.Open();
            var tried = new HashSet<string>();
            using (var open = conn.CreateCommand())
            {
                open.CommandText = @"SELECT DISTINCT er.conversation_id FROM extraction_results er
                    LEFT JOIN extraction_cursors ec ON ec.conversation_id = er.conversation_id
                    WHERE er.window_end_sent_at > COALESCE(ec.last_extracted_sent_at, 0)
                      AND (er.status LIKE 'failed%' OR er.status LIKE 'unavailable%')";
                using var t = open.ExecuteReader();
                while (t.Read()) tried.Add(t.GetString(0));
            }
            using var cmd = conn.CreateCommand();
            // Conversations where a Tracked person speaks. Self-disclosure-flagged
            // conversations jump the queue (priority from extraction_cursors), then
            // most recently active first.
            cmd.CommandText = @"SELECT m.conversation_id, MAX(m.sent_at) AS latest,
                       COALESCE((SELECT priority FROM extraction_cursors ec WHERE ec.conversation_id = m.conversation_id), 0) AS prio
                FROM messages m
                JOIN platform_identities pi ON pi.identity_id = m.author_identity_id
                JOIN persons p ON p.person_id = pi.person_id
                WHERE p.tier = 'tracked'
                GROUP BY m.conversation_id
                ORDER BY prio DESC, latest DESC";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string convId = r.GetString(0);
                (tried.Contains(convId) ? retries : untried).Enqueue(convId);
            }
            return (untried, retries);
        }

        /// <summary>
        /// Single-message self-disclosure check: high personal-info density in one
        /// message ("i'm 17 btw, my brother jake…") fast-tracks its conversation to the
        /// front of the next extraction pass.
        /// </summary>
        public static bool IsSelfDisclosure(string? content)
        {
            if (string.IsNullOrWhiteSpace(content) || content.Length < 15) return false;
            return DensitySignals.Matches(content).Count >= 3;
        }

        /// <summary>Flags a conversation for priority extraction (idempotent).</summary>
        public async Task MarkConversationPriorityAsync(string platform, string channelId)
        {
            // Conversations are keyed by (platform, channel_id); resolve the actual id.
            string? convId;
            using (var conn = db.Open())
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT conversation_id FROM conversations WHERE platform=$p AND channel_id=$c";
                cmd.Parameters.AddWithValue("$p", platform);
                cmd.Parameters.AddWithValue("$c", channelId);
                convId = cmd.ExecuteScalar() as string;
            }
            if (convId == null) return;

            await db.WriteLock.WaitAsync();
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO extraction_cursors(conversation_id, last_extracted_sent_at, priority)
                    VALUES($c, 0, 1)
                    ON CONFLICT(conversation_id) DO UPDATE SET priority=1";
                cmd.Parameters.AddWithValue("$c", convId);
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        private long LoadWatermark(string convId)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT last_extracted_sent_at FROM extraction_cursors WHERE conversation_id=$c";
            cmd.Parameters.AddWithValue("$c", convId);
            return cmd.ExecuteScalar() is long l ? l : 0;
        }

        private List<WindowMessage> LoadFreshMessages(string convId)
        {
            long watermark = LoadWatermark(convId);
            var list = new List<WindowMessage>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT m.message_id, m.author_identity_id, m.sent_at, m.content, m.reply_to_message_id,
                       COALESCE(p.display_name, pi.platform_username, m.author_identity_id)
                FROM messages m
                LEFT JOIN platform_identities pi ON pi.identity_id = m.author_identity_id
                LEFT JOIN persons p ON p.person_id = pi.person_id
                WHERE m.conversation_id=$c AND m.sent_at > $w AND m.content IS NOT NULL AND length(m.content) > 0
                ORDER BY m.sent_at ASC
                LIMIT 4000";
            cmd.Parameters.AddWithValue("$c", convId);
            cmd.Parameters.AddWithValue("$w", watermark);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new WindowMessage
                {
                    MessageId = r.GetString(0),
                    AuthorIdentityId = r.GetString(1),
                    SentAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(2)).UtcDateTime,
                    Content = r.IsDBNull(3) ? "" : r.GetString(3),
                    ReplyToMessageId = r.IsDBNull(4) ? null : r.GetString(4),
                    DisplayName = r.IsDBNull(5) ? "" : r.GetString(5),
                });
            }
            return list;
        }

        private (string Label, Dictionary<string, string> IdentityNames) BuildContext(string convId, List<WindowMessage> msgs)
        {
            string label = convId;
            using (var conn = db.Open())
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT kind, guild_name, title FROM conversations WHERE conversation_id=$c";
                cmd.Parameters.AddWithValue("$c", convId);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    string kind = r.IsDBNull(0) ? "" : r.GetString(0);
                    string? guild = r.IsDBNull(1) ? null : r.GetString(1);
                    string? title = r.IsDBNull(2) ? null : r.GetString(2);
                    label = kind switch
                    {
                        "dm" => "private DM (1-on-1 — disclosures here are high-trust)",
                        "group_dm" => $"group DM '{title ?? "untitled"}'",
                        _ => $"public server channel {guild ?? "?"}#{title ?? "?"} (public-facing persona)",
                    };
                }
            }
            var names = msgs.GroupBy(m => m.AuthorIdentityId)
                            .ToDictionary(g => g.Key, g => g.First().DisplayName);
            return (label, names);
        }

        // Assigns #numbers, participant letters, and in-window reply links.
        private static void NumberWindow(List<WindowMessage> window)
        {
            var letters = new Dictionary<string, string>();
            var numberByMessageId = new Dictionary<string, int>();
            for (int i = 0; i < window.Count; i++)
            {
                var m = window[i];
                m.Number = i + 1;
                numberByMessageId[m.MessageId] = m.Number;
                if (!letters.TryGetValue(m.AuthorIdentityId, out var letter))
                {
                    letter = LetterFor(letters.Count);
                    letters[m.AuthorIdentityId] = letter;
                }
                m.ParticipantLetter = letter;
            }
            foreach (var m in window)
            {
                m.ReplyToNumber = m.ReplyToMessageId != null && numberByMessageId.TryGetValue(m.ReplyToMessageId, out int n)
                    ? n : null;
            }
        }

        private static string LetterFor(int idx)
        {
            const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
            return idx < alphabet.Length ? alphabet[idx].ToString() : "P" + idx;
        }

        // ── Density pre-filter: spend the LLM budget where the information is ──
        private static readonly Regex DensitySignals = new(
            @"\bmy\s+\w|\bi'?m\b|\bi\s+am\b|\bi\s+live\b|\bi\s+work\b|\bborn\b|\bbirthday\b|\bschool\b|\buni\b|\bcollege\b|\bjob\b|\bmum\b|\bmom\b|\bdad\b|\bbrother\b|\bsister\b|\bgirlfriend\b|\bboyfriend\b|\bgf\b|\bbf\b|\bage\b|\byears?\s+old\b|\bmoved?\b|\bexams?\b|\b(19|20)\d\d\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static int DensityScore(List<WindowMessage> window)
        {
            int score = 0;
            foreach (var m in window)
            {
                if (string.IsNullOrEmpty(m.Content)) continue;
                score += DensitySignals.Matches(m.Content).Count;
                if (m.Content.Contains('?')) score++;
                if (m.ReplyToNumber.HasValue) score++; // threaded exchanges carry Q&A
            }
            return score;
        }

        // ── LLM extraction for one window ──

        /// <summary>A usable reply with the maps that turn its letters and #numbers back into ids.</summary>
        private sealed record WindowExtraction(JObject Payload, Dictionary<string, string> LetterToIdentity,
            Dictionary<int, WindowMessage> NumberToMessage);

        private static async Task<(WindowOutcome Outcome, WindowExtraction? Extraction, string? Error, string? Reply)> ExtractWindowAsync(
            AskModel ask, string label, Dictionary<string, string> identityNames, List<WindowMessage> window, Action<Exception, string> logError)
        {
            // letter → identity map for this window
            var letterToIdentity = window
                .GroupBy(m => m.ParticipantLetter)
                .ToDictionary(g => g.Key, g => g.First().AuthorIdentityId);
            var participants = letterToIdentity
                .Select(kv => (kv.Key, identityNames.TryGetValue(kv.Value, out var n) ? n : kv.Value))
                .OrderBy(p => p.Key)
                .ToList();
            var numberToMessage = window.ToDictionary(m => m.Number);

            string prompt = ExtractionPromptBuilder.BuildUserPrompt(label, participants, window);

            KliveLLM.KliveLLM.KliveLLMResponse? resp;
            try { resp = await ask(prompt); }
            catch (Exception ex)
            {
                logError(ex, "Extraction LLM call threw");
                bool unavailable = ex is System.Net.Http.HttpRequestException and not KliveLLM.RemoteLLMException
                {
                    Kind: KliveLLM.RemoteLLMFailureKind.Unknown or KliveLLM.RemoteLLMFailureKind.Timeout
                        or KliveLLM.RemoteLLMFailureKind.InvalidRequest or KliveLLM.RemoteLLMFailureKind.EmptyResponse
                };
                return (unavailable ? WindowOutcome.Unavailable : WindowOutcome.NoReply, null, ex.Message, null);
            }
            if (resp == null) return (WindowOutcome.NoModel, null, null, null);
            if (!resp.Success)
                return (OmniscienceLlm.WasCutOff(resp) ? WindowOutcome.Unusable : WindowOutcome.NoReply, null, resp.ErrorMessage, null);
            if (string.IsNullOrWhiteSpace(resp.Response)) return (WindowOutcome.NoReply, null, "empty reply", null);

            try
            {
                string raw = resp.Response;
                int start = raw.IndexOf('{');
                int end = raw.LastIndexOf('}');
                if (start < 0 || end <= start) throw new FormatException("no JSON object in response");
                var payload = JObject.Parse(raw[start..(end + 1)]);
                return (WindowOutcome.Extracted, new WindowExtraction(payload, letterToIdentity, numberToMessage), null, null);
            }
            catch (Exception)
            {
                return (WindowOutcome.Unusable, null, "unparseable JSON", resp.Response);
            }
        }

        /// <summary>
        /// Stores a finished window: its record, the rows extracted from it and the watermark, all in
        /// one transaction, so an interrupted pass neither repeats a stored window nor loses one.
        /// </summary>
        private Task FinishWindowAsync(string convId, List<WindowMessage> window, string status, string? error,
            WindowExtraction? extraction, CancellationToken ct) => InTransactionAsync((conn, tx) =>
        {
            string? payloadJson = null;
            if (extraction != null)
            {
                // Persist the letter→identity and number→message maps alongside the raw output
                // so stage 2 (graph assembly) can replay windows without re-calling the LLM.
                payloadJson = new JObject(
                    new JProperty("participants", new JObject(extraction.LetterToIdentity.Select(kv => new JProperty(kv.Key, kv.Value)))),
                    new JProperty("message_ids", new JObject(extraction.NumberToMessage.Select(kv =>
                        new JProperty(kv.Key.ToString(), new JObject(
                            new JProperty("id", kv.Value.MessageId),
                            new JProperty("at", new DateTimeOffset(kv.Value.SentAt).ToUnixTimeMilliseconds())))))),
                    new JProperty("extraction", extraction.Payload)).ToString(Newtonsoft.Json.Formatting.None);
                PersistStructuredRows(conn, tx, convId, extraction);
            }
            RecordWindow(conn, tx, convId, window, status, payloadJson, error);
            SaveCursor(conn, tx, convId, EndOf(window));
        }, ct);

        private async Task<string> RecordFailureAsync(string convId, List<WindowMessage> window, string status, string? error, string? reply, CancellationToken ct)
        {
            string id = "";
            await InTransactionAsync((conn, tx) => id = RecordWindow(conn, tx, convId, window, status, reply, error), ct);
            return id;
        }

        private async Task CountAsFailuresAsync(List<string> windowIds, CancellationToken ct)
        {
            if (windowIds.Count == 0) return;
            await InTransactionAsync((conn, tx) =>
            {
                foreach (var id in windowIds)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE extraction_results SET status='failed' || substr(status, length('unavailable') + 1) WHERE window_id=$id";
                    cmd.Parameters.AddWithValue("$id", id);
                    cmd.ExecuteNonQuery();
                }
            }, ct);
        }

        private async Task InTransactionAsync(Action<SqliteConnection, SqliteTransaction> write, CancellationToken ct)
        {
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                write(conn, tx);
                tx.Commit();
            }
            finally { db.WriteLock.Release(); }
        }

        /// <summary>How many recorded tries at the first message after the watermark failed because of the window.</summary>
        private int CountFailures(string convId, DateTime firstUnread)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT COUNT(*) FROM extraction_results
                WHERE conversation_id=$c AND window_end_sent_at >= $t AND window_start_sent_at <= $t
                  AND (status='failed' OR status LIKE 'failed:%')";
            cmd.Parameters.AddWithValue("$c", convId);
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(firstUnread).ToUnixTimeMilliseconds());
            return Convert.ToInt32(cmd.ExecuteScalar());
        }

        // The model does not always keep to the schema: anything but a plain value reads as absent.
        private static string? Text(JToken? token)
            => token is JValue { Value: not null } value ? value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;

        private static void PersistStructuredRows(SqliteConnection conn, SqliteTransaction tx, string convId, WindowExtraction extraction)
        {
            var (payload, letterToIdentity, numberToMessage) = extraction;
            string? Identity(string? letter) =>
                letter != null && letterToIdentity.TryGetValue(letter.Trim(), out var id) ? id : null;
            WindowMessage? Msg(JToken? numTok)
            {
                int? n = numTok?.Type == JTokenType.Integer ? (int?)numTok.Value<int>() : null;
                return n.HasValue && numberToMessage.TryGetValue(n.Value, out var m) ? m : null;
            }
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (payload["qa_pairs"] is JArray qas)
            {
                foreach (var qa in qas.OfType<JObject>())
                {
                    string question = Text(qa["question"]) ?? "";
                    string answer = Text(qa["answer"]) ?? "";
                    if (question.Length == 0 || answer.Length == 0) continue;
                    var qMsg = Msg(qa["question_msg"]);
                    var aMsg = Msg(qa["answer_msg"]);
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT INTO qa_pairs(asker_identity_id, answerer_identity_id, question, answer, category,
                            question_message_id, answer_message_id, conversation_id, occurred_at, extracted_at)
                        VALUES($ask,$ans,$q,$a,$cat,$qm,$am,$c,$t,$now)";
                    cmd.Parameters.AddWithValue("$ask", (object?)Identity(Text(qa["asker"])) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$ans", (object?)Identity(Text(qa["answerer"])) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$q", question);
                    cmd.Parameters.AddWithValue("$a", answer);
                    cmd.Parameters.AddWithValue("$cat", (object?)Text(qa["category"]) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$qm", (object?)qMsg?.MessageId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$am", (object?)aMsg?.MessageId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$c", convId);
                    cmd.Parameters.AddWithValue("$t", aMsg != null ? new DateTimeOffset(aMsg.SentAt).ToUnixTimeMilliseconds() : now);
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.ExecuteNonQuery();
                }
            }

            if (payload["name_usages"] is JArray usages)
            {
                foreach (var u in usages.OfType<JObject>())
                {
                    string name = (Text(u["name"]) ?? "").Trim();
                    if (name.Length is < 2 or > 32) continue;
                    string type = (Text(u["type"]) ?? "third_person").Trim();
                    var evMsg = Msg((u["evidence"] as JArray)?.FirstOrDefault());
                    string? targetIdentity = Identity(Text(u["target"]));
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = @"INSERT INTO name_usages(speaker_identity_id, name_used, usage_type, target_identity_id,
                            target_hint, evidence_message_id, conversation_id, occurred_at, extracted_at)
                        VALUES($sp,$n,$ty,$tg,$hint,$ev,$c,$t,$now)";
                    cmd.Parameters.AddWithValue("$sp", (object?)Identity(Text(u["speaker"])) ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$n", name.ToLowerInvariant());
                    cmd.Parameters.AddWithValue("$ty", type);
                    cmd.Parameters.AddWithValue("$tg", (object?)targetIdentity ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$hint", targetIdentity == null ? (object)(Text(u["target"]) ?? "") : DBNull.Value);
                    cmd.Parameters.AddWithValue("$ev", (object?)evMsg?.MessageId ?? DBNull.Value);
                    cmd.Parameters.AddWithValue("$c", convId);
                    cmd.Parameters.AddWithValue("$t", evMsg != null ? new DateTimeOffset(evMsg.SentAt).ToUnixTimeMilliseconds() : now);
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        private static string RecordWindow(SqliteConnection conn, SqliteTransaction tx, string convId, List<WindowMessage> window, string status, string? payloadJson, string? error)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO extraction_results(window_id, conversation_id, window_start_sent_at, window_end_sent_at,
                    message_count, extracted_at, model_used, status, payload_json)
                VALUES($id,$c,$s,$e,$n,$t,$m,$st,$p)";
            string id = Guid.NewGuid().ToString("N");
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$c", convId);
            cmd.Parameters.AddWithValue("$s", new DateTimeOffset(window[0].SentAt).ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$e", EndOf(window));
            cmd.Parameters.AddWithValue("$n", window.Count);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.Parameters.AddWithValue("$m", "KliveLLM-free");
            cmd.Parameters.AddWithValue("$st", status + (error != null ? ":" + Truncate(error, 200) : ""));
            cmd.Parameters.AddWithValue("$p", (object?)payloadJson ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            return id;
        }

        private static void SaveCursor(SqliteConnection conn, SqliteTransaction tx, string convId, long watermark)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT INTO extraction_cursors(conversation_id, last_extracted_sent_at, last_run_at)
                VALUES($c,$w,$t)
                ON CONFLICT(conversation_id) DO UPDATE SET
                    last_extracted_sent_at=MAX(extraction_cursors.last_extracted_sent_at, excluded.last_extracted_sent_at),
                    last_run_at=excluded.last_run_at";
            cmd.Parameters.AddWithValue("$c", convId);
            cmd.Parameters.AddWithValue("$w", watermark);
            cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            cmd.ExecuteNonQuery();
        }

        // Fast-track consumed: only once everything that could be read of the conversation has been.
        private Task ClearPriorityAsync(string convId, CancellationToken ct) => InTransactionAsync((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE extraction_cursors SET priority=0 WHERE conversation_id=$c";
            cmd.Parameters.AddWithValue("$c", convId);
            cmd.ExecuteNonQuery();
        }, ct);

        // ── Deterministic stimulus→reply harvest (no LLM): replica training fuel ──
        private async Task<int> HarvestStimulusReplyPairsAsync(string convId, List<WindowMessage> fresh, CancellationToken ct)
        {
            var trackedIdentities = LoadTrackedIdentities();
            var byId = fresh.ToDictionary(m => m.MessageId);
            var pairs = new List<(string Replier, string? StimId, string ReplyId, string Stim, string Reply, long At)>();

            for (int i = 0; i < fresh.Count; i++)
            {
                var m = fresh[i];
                if (!trackedIdentities.Contains(m.AuthorIdentityId)) continue;
                if (string.IsNullOrWhiteSpace(m.Content) || m.Content.Length < 2) continue;

                WindowMessage? stimulus = null;
                // Explicit reply beats adjacency.
                if (m.ReplyToMessageId != null && byId.TryGetValue(m.ReplyToMessageId, out var replied)
                    && replied.AuthorIdentityId != m.AuthorIdentityId)
                {
                    stimulus = replied;
                }
                if (stimulus == null && i > 0)
                {
                    var prev = fresh[i - 1];
                    if (prev.AuthorIdentityId != m.AuthorIdentityId && m.SentAt - prev.SentAt <= StimulusAdjacency)
                        stimulus = prev;
                }
                if (stimulus == null || string.IsNullOrWhiteSpace(stimulus.Content)) continue;

                pairs.Add((m.AuthorIdentityId, stimulus.MessageId, m.MessageId,
                    Truncate(stimulus.Content, 500), Truncate(m.Content, 500),
                    new DateTimeOffset(m.SentAt).ToUnixTimeMilliseconds()));
            }
            if (pairs.Count == 0) return 0;

            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"INSERT OR IGNORE INTO stimulus_reply_pairs
                    (replier_identity_id, stimulus_message_id, reply_message_id, stimulus_text, reply_text, conversation_id, occurred_at)
                    VALUES($r,$sm,$rm,$st,$rt,$c,$t)";
                var pr = cmd.Parameters.Add("$r", SqliteType.Text);
                var psm = cmd.Parameters.Add("$sm", SqliteType.Text);
                var prm = cmd.Parameters.Add("$rm", SqliteType.Text);
                var pst = cmd.Parameters.Add("$st", SqliteType.Text);
                var prt = cmd.Parameters.Add("$rt", SqliteType.Text);
                var pc = cmd.Parameters.Add("$c", SqliteType.Text);
                var pt = cmd.Parameters.Add("$t", SqliteType.Integer);
                foreach (var p in pairs)
                {
                    pr.Value = p.Replier;
                    psm.Value = (object?)p.StimId ?? DBNull.Value;
                    prm.Value = p.ReplyId;
                    pst.Value = p.Stim;
                    prt.Value = p.Reply;
                    pc.Value = convId;
                    pt.Value = p.At;
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
            }
            finally { db.WriteLock.Release(); }
            return pairs.Count;
        }

        private HashSet<string> LoadTrackedIdentities()
        {
            var set = new HashSet<string>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT pi.identity_id FROM platform_identities pi
                JOIN persons p ON p.person_id = pi.person_id WHERE p.tier='tracked'";
            using var r = cmd.ExecuteReader();
            while (r.Read()) set.Add(r.GetString(0));
            return set;
        }

        private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";
    }
}
