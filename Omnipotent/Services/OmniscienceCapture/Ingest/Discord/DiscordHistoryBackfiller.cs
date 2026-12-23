using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Services.OmniscienceCapture.Domain;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Omnipotent.Services.OmniscienceCapture.Ingest.Discord
{
    /// <summary>
    /// Walks every visible DM and guild text channel for a given source. Each run first
    /// pages forward from the newest message read in order (latest_message_id), which
    /// recovers anything sent while the gateway was down, then paginates backwards via
    /// /channels/{id}/messages?before= through older history. Persists ingest_cursors so
    /// a restart can pick up where it left off.
    /// </summary>
    public class DiscordHistoryBackfiller
    {
        // A run of channel failures in a row means Discord or the network is down, not one bad channel.
        private const int MaxConsecutiveChannelFailures = 10;

        private readonly OmniscienceCapture service;
        private readonly OmniscienceDb db;
        private readonly DiscordRestClient rest;
        private readonly IngestPipeline pipeline;
        private readonly string sourceId;
        private readonly DateTime sessionStartedAt;
        // "Everything after the start of the channel", as a forward cursor.
        private const string StartOfChannel = "0";
        private int catchUpRequested;
        private bool runComplete;

        private sealed class ChannelRef
        {
            public JObject Channel = new();
            public string? GuildId;
            public string? GuildName;
        }

        /// <param name="sessionStartedAt">When this source's gateway connected. A channel with no forward
        /// cursor yet catches up from the newest message stored before then, so live messages received
        /// since cannot hide a gap behind them.</param>
        public DiscordHistoryBackfiller(OmniscienceCapture service, OmniscienceDb db, DiscordRestClient rest, IngestPipeline pipeline, string sourceId,
            DateTime? sessionStartedAt = null)
        {
            this.service = service;
            this.db = db;
            this.rest = rest;
            this.pipeline = pipeline;
            this.sourceId = sourceId;
            this.sessionStartedAt = sessionStartedAt ?? DateTime.UtcNow;
        }

        /// <summary>
        /// Asks this run to page every channel forward again at its next step, e.g. after the gateway
        /// reconnected. Requests made while one is pending are folded into it.
        /// </summary>
        public void RequestCatchUp() => Interlocked.Exchange(ref catchUpRequested, 1);

        /// <summary>A catch-up was requested after this run's last chance to do it.</summary>
        public bool CatchUpPending => Volatile.Read(ref catchUpRequested) != 0;

        public async Task RunAsync(CancellationToken ct)
        {
            runComplete = true;
            Interlocked.Exchange(ref catchUpRequested, 0);

            var channels = await EnumerateChannelsAsync(ct);
            await CatchUpAsync(channels, ct);

            // Per user policy: DMs first, then guilds ordered ascending by approximate_member_count
            // so smaller communities ingest before huge ones (EnumerateChannelsAsync keeps that order).
            int failures = 0;
            foreach (var c in channels)
            {
                ct.ThrowIfCancellationRequested();
                await CatchUpIfRequestedAsync(ct);
                try
                {
                    await BackfillChannelAsync(c, ct);
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    runComplete = false;
                    _ = service.ServiceLogError(ex, $"Backfill failed for {Describe(c)}");
                    if (++failures >= MaxConsecutiveChannelFailures)
                    {
                        await service.ServiceLog($"Discord backfill stopped after {failures} channel failures in a row; the rest waits for the next run.");
                        break;
                    }
                }
            }
            await CatchUpIfRequestedAsync(ct);

            // Mark source synced only when every channel was listed and walked.
            if (!runComplete)
            {
                await service.ServiceLog("Discord backfill finished with failures; last full sync not updated.");
                return;
            }
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE harvest_sources SET last_full_sync_at=$ts WHERE source_id=$id";
                cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$id", sourceId);
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        private async Task<List<ChannelRef>> EnumerateChannelsAsync(CancellationToken ct)
        {
            var list = new List<ChannelRef>();

            // ── DMs ──
            try
            {
                if (await rest.GetDmChannelsAsync(ct) is JArray dms)
                    foreach (var ch in dms.OfType<JObject>())
                        list.Add(new ChannelRef { Channel = ch });
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                runComplete = false;
                _ = service.ServiceLogError(ex, "Backfill DM enumeration failed");
            }

            // ── Guilds ──
            try
            {
                if (await rest.GetGuildsAsync(ct) is JArray guilds)
                {
                    var ordered = guilds.OfType<JObject>()
                        .OrderBy(g => g.Value<int?>("approximate_member_count") ?? int.MaxValue)
                        .ToList();
                    foreach (var g in ordered)
                    {
                        ct.ThrowIfCancellationRequested();
                        string gid = g.Value<string>("id") ?? "";
                        string gname = g.Value<string>("name") ?? "";
                        try
                        {
                            if (await rest.GetGuildChannelsAsync(gid, ct) is not JArray channels) continue;
                            foreach (var ch in channels.OfType<JObject>())
                            {
                                int type = ch.Value<int?>("type") ?? -1;
                                // 0 = GUILD_TEXT, 5 = ANNOUNCEMENT, 11 = PUBLIC_THREAD, 12 = PRIVATE_THREAD, 15 = FORUM
                                if (type != 0 && type != 5) continue;
                                list.Add(new ChannelRef { Channel = ch, GuildId = gid, GuildName = gname });
                            }
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            runComplete = false;
                            _ = service.ServiceLogError(ex, $"Backfill failed for guild {gname}");
                        }
                        // Pace ourselves to look human and avoid 429 storms.
                        await Task.Delay(550, ct);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                runComplete = false;
                _ = service.ServiceLogError(ex, "Backfill guild enumeration failed");
            }
            return list;
        }

        private async Task CatchUpIfRequestedAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref catchUpRequested, 0) == 0) return;
            // Listed again: the channels' last_message_id must be current to tell which have new messages.
            var fresh = await EnumerateChannelsAsync(ct);
            await CatchUpAsync(fresh, ct);
        }

        private async Task CatchUpAsync(List<ChannelRef> channels, CancellationToken ct)
        {
            int failures = 0;
            foreach (var c in channels)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await CatchUpChannelAsync(c, ct);
                    failures = 0;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    runComplete = false;
                    _ = service.ServiceLogError(ex, $"Discord catch-up failed for {Describe(c)}");
                    if (++failures >= MaxConsecutiveChannelFailures) return;
                }
            }
        }

        private static (string ChannelId, string ConvKind, string? Title) ChannelInfo(JObject ch)
        {
            string channelId = ch.Value<string>("id") ?? "";
            int chType = ch.Value<int?>("type") ?? 0;
            string convKind = chType switch
            {
                1 => "dm",
                3 => "group_dm",
                _ => "guild_channel",
            };
            string? title = ch.Value<string>("name");
            if (convKind == "dm")
            {
                var rec = ch["recipients"] as JArray;
                title = rec?.OfType<JObject>().Select(r => r.Value<string>("global_name") ?? r.Value<string>("username")).FirstOrDefault();
            }
            return (channelId, convKind, title);
        }

        private static string Describe(ChannelRef c)
        {
            var (channelId, convKind, title) = ChannelInfo(c.Channel);
            return c.GuildName != null ? $"{c.GuildName}#{title ?? channelId}" : $"{convKind}/{title ?? channelId}";
        }

        /// <summary>Discord ids are snowflakes: numeric order is time order.</summary>
        internal static int CompareSnowflakes(string a, string b)
        {
            if (ulong.TryParse(a, out var x) && ulong.TryParse(b, out var y)) return x.CompareTo(y);
            return a.Length != b.Length ? a.Length.CompareTo(b.Length) : string.CompareOrdinal(a, b);
        }

        private async Task IngestPageAsync(JArray page, ChannelRef c, string convKind, string? title, CancellationToken ct)
        {
            // Oldest first, so a failure part-way through a page never leaves a newer message stored ahead of a gap.
            var ordered = page.OfType<JObject>()
                .Where(m => !string.IsNullOrEmpty(m.Value<string>("id")))
                .OrderBy(m => m.Value<string>("id")!, Comparer<string>.Create(CompareSnowflakes));
            var messages = new List<HarvestedMessage>(page.Count);
            ExceptionDispatchInfo? unreadable = null;
            try
            {
                // Group DM recipients are part of the channel object: stamp them as participants
                // so social graph captures them even from messages that never mention them.
                var recipients = convKind != "guild_channel" && c.Channel["recipients"] is JArray recArr
                    ? recArr.OfType<JObject>().Select(r => DiscordNormaliser.IdentityFromJson(r)).ToList()
                    : new List<HarvestedIdentity>();
                foreach (var m in ordered)
                {
                    var hm = DiscordNormaliser.MessageFromJson(m, c.GuildId, c.GuildName, convKind, title);
                    hm.Participants.AddRange(recipients);
                    messages.Add(hm);
                }
            }
            catch (Exception ex) { unreadable = ExceptionDispatchInfo.Capture(ex); }

            // What came before a message that cannot be read is stored all the same.
            await pipeline.IngestPageAsync(messages, ct);
            unreadable?.Throw();
        }

        private static string? NewestId(JArray page) =>
            page.OfType<JObject>().Select(m => m.Value<string>("id")).Where(id => !string.IsNullOrEmpty(id))
                .Aggregate((string?)null, (best, id) => best == null || CompareSnowflakes(id!, best) > 0 ? id : best);

        private static string? OldestId(JArray page) =>
            page.OfType<JObject>().Select(m => m.Value<string>("id")).Where(id => !string.IsNullOrEmpty(id))
                .Aggregate((string?)null, (best, id) => best == null || CompareSnowflakes(id!, best) < 0 ? id : best);

        // ── Forward: everything after the newest message read in order ──
        private async Task CatchUpChannelAsync(ChannelRef c, CancellationToken ct)
        {
            var (channelId, convKind, title) = ChannelInfo(c.Channel);
            if (string.IsNullOrEmpty(channelId)) return;
            string conversationId = DiscordNormaliser.Platform + ":" + channelId;

            var (_, latest, fully) = ReadCursor(conversationId);
            // Cursors written before forward paging existed have no latest: start from the newest message
            // stored before this session began. A channel never read at all is left to the backward walk,
            // which starts at the newest message and records it.
            string? after = latest ?? NewestStoredBefore(conversationId, sessionStartedAt);
            // A DM marked done with nothing stored was empty when it was walked, so all of it is new.
            // (A guild channel in that state may just as well be one this account cannot read.)
            if (after == null && fully && convKind != "guild_channel") after = StartOfChannel;
            if (after == null) return;

            // Nothing newer than the cursor, or still nothing at all in a channel that was empty.
            string? head = c.Channel.Value<string>("last_message_id");
            if (string.IsNullOrEmpty(head) ? after == StartOfChannel : CompareSnowflakes(head, after) <= 0)
            {
                if (latest == null) WriteCursor(conversationId, null, after, fully);
                return;
            }

            int pages = 0, count = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                JArray? page;
                try
                {
                    page = await rest.GetMessagesAfterAsync(channelId, after, 100, ct) as JArray;
                }
                catch (System.Net.Http.HttpRequestException ex) when ((int?)(ex.StatusCode) is 403 or 404)
                {
                    return; // no access any more; the backward walk records it
                }
                if (page == null || page.Count == 0) break;

                await IngestPageAsync(page, c, convKind, title, ct);
                string? newest = NewestId(page);
                if (newest == null || CompareSnowflakes(newest, after) <= 0) break;
                after = newest;
                WriteCursor(conversationId, null, after, fully);
                pages++;
                count += page.Count;

                // Pace ourselves to look human and avoid 429 storms.
                await Task.Delay(550, ct);
                if (page.Count < 100) break;
            }
            if (latest == null && pages == 0) WriteCursor(conversationId, null, after, fully);
            if (count > 0)
                await service.ServiceLog($"Caught up {count} missed msgs from {convKind}/{title ?? channelId}");
        }

        // ── Backward: older history, resumed from earliest_message_id ──
        private async Task BackfillChannelAsync(ChannelRef c, CancellationToken ct)
        {
            JObject ch = c.Channel;
            string? guildId = c.GuildId, guildName = c.GuildName;
            var (channelId, convKind, title) = ChannelInfo(ch);
            if (string.IsNullOrEmpty(channelId)) return;

            string conversationId = DiscordNormaliser.Platform + ":" + channelId;

            // Stamp title / guild_name on the conversation row immediately, even if it was already
            // ingested before this code path knew about names. We only fill nulls, never overwrite.
            // The kind is corrected from the channel type: a group DM first seen live was stored as 'dm'.
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"UPDATE conversations
                    SET title = COALESCE(title, $t),
                        guild_name = COALESCE(guild_name, $gn),
                        guild_id = COALESCE(guild_id, $g),
                        kind = CASE WHEN kind IS NULL OR kind='' OR (kind='guild_channel' AND $k IN ('dm','group_dm'))
                                         OR (kind='dm' AND $k='group_dm') THEN $k ELSE kind END
                    WHERE conversation_id=$id";
                cmd.Parameters.AddWithValue("$id", conversationId);
                cmd.Parameters.AddWithValue("$t", (object?)title ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$gn", (object?)guildName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$g", (object?)guildId ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$k", convKind);
                cmd.ExecuteNonQuery();
            }
            catch { /* best-effort metadata stamp */ }
            finally { db.WriteLock.Release(); }

            (string? earliest, string? latest, bool fully) = ReadCursor(conversationId);

            string? cursor = earliest;
            int batches = 0;
            while (!fully)
            {
                ct.ThrowIfCancellationRequested();
                await CatchUpIfRequestedAsync(ct);
                JArray? page;
                try
                {
                    page = await rest.GetMessagesBeforeAsync(channelId, cursor, 100, ct) as JArray;
                }
                catch (System.Net.Http.HttpRequestException ex) when ((int?)(ex.StatusCode) is 403 or 404)
                {
                    // No access; mark fully done so we don't keep retrying. A 401 is about the token, not
                    // this channel, so it counts as a failure and leaves every cursor as it was.
                    WriteCursor(conversationId, cursor, null, fully: true);
                    return;
                }

                if (page == null || page.Count == 0)
                {
                    // Empty from the first page: forward catch-up takes whatever is sent from now on.
                    WriteCursor(conversationId, cursor, cursor == null && latest == null ? StartOfChannel : null, fully: true);
                    return;
                }

                await IngestPageAsync(page, c, convKind, title, ct);

                // The first page of a fresh walk starts at the newest message: forward catch-up resumes there.
                string? newest = latest == null && cursor == null ? NewestId(page) : null;
                if (newest != null) latest = newest;

                // Oldest message in page becomes the next "before" cursor.
                cursor = OldestId(page) ?? cursor;
                WriteCursor(conversationId, cursor, newest, fully: false);

                batches++;
                if (batches % 5 == 0)
                    await service.ServiceLog($"Backfilled {batches * 100}+ msgs from {convKind}/{title ?? channelId}");

                // Pace ourselves to look human and avoid 429 storms.
                await Task.Delay(550, ct);
            }
        }

        private string? NewestStoredBefore(string conversationId, DateTime before)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT platform_message_id FROM messages
                WHERE conversation_id=$c AND sent_at < $t ORDER BY sent_at DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$c", conversationId);
            cmd.Parameters.AddWithValue("$t", new DateTimeOffset(DateTime.SpecifyKind(before, DateTimeKind.Utc)).ToUnixTimeMilliseconds());
            return cmd.ExecuteScalar() as string;
        }

        private (string? earliest, string? latest, bool fully) ReadCursor(string conversationId)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT earliest_message_id, latest_message_id, fully_backfilled FROM ingest_cursors WHERE source_id=$s AND conversation_id=$c";
            cmd.Parameters.AddWithValue("$s", sourceId);
            cmd.Parameters.AddWithValue("$c", conversationId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return (null, null, false);
            string? earliest = r.IsDBNull(0) ? null : r.GetString(0);
            string? latest = r.IsDBNull(1) ? null : r.GetString(1);
            bool fully = r.GetInt64(2) != 0;
            return (earliest, latest, fully);
        }

        private void WriteCursor(string conversationId, string? earliest, string? latest, bool fully)
        {
            db.WriteLock.Wait();
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO ingest_cursors(source_id, conversation_id, earliest_message_id, latest_message_id, fully_backfilled, last_synced_at)
                    VALUES($s,$c,$e,$l,$f,$ts)
                    ON CONFLICT(source_id, conversation_id) DO UPDATE SET
                        earliest_message_id=COALESCE(excluded.earliest_message_id, earliest_message_id),
                        latest_message_id=COALESCE(excluded.latest_message_id, latest_message_id),
                        fully_backfilled=excluded.fully_backfilled,
                        last_synced_at=excluded.last_synced_at";
                cmd.Parameters.AddWithValue("$s", sourceId);
                cmd.Parameters.AddWithValue("$c", conversationId);
                cmd.Parameters.AddWithValue("$e", (object?)earliest ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$l", (object?)latest ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$f", fully ? 1 : 0);
                cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }
    }
}
