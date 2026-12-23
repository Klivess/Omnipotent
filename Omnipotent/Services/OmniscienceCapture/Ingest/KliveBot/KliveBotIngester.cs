using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.OmniscienceCapture.Domain;
using Omnipotent.Services.OmniscienceCapture.Ingest.Discord;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.OmniscienceCapture.Ingest.KliveBot
{
    /// <summary>
    /// Second Discord sensor: bridges the KliveBot DSharpPlus client into the ingest
    /// pipeline. Everything the bot can see — every message in every server it's in,
    /// DMs sent to it, reactions, typing, voice states — flows through the same
    /// normaliser and dedupe path as the user-token gateway, so overlapping coverage
    /// is free. Also runs a polite REST backfill through the bot token, which first pages forward
    /// over what was sent while the bot was offline.
    /// Guild message *content* requires the privileged message-content intent.
    /// </summary>
    public class KliveBotIngester
    {
        private const string CursorSourceId = "klivebot";

        private readonly OmniscienceCapture service;
        private readonly OmniscienceDb db;
        private readonly IngestPipeline pipeline;
        private readonly DiscordEventRecorder recorder;
        private static readonly TimeSpan ClientCheckInterval = TimeSpan.FromSeconds(2);
        private DiscordClient? client;
        private CancellationTokenSource? clientCts; // ends with the client it was made for
        private readonly SemaphoreSlim newSession = new(0); // one release per gateway session begun since the last catch-up
        private long connectedAtMs; // when the oldest gateway session not caught up yet began, else the current one
        private long sessionBeganAt; // the latest one, as a Stopwatch timestamp

        public KliveBotIngester(OmniscienceCapture service, OmniscienceDb db, IngestPipeline pipeline, DiscordEventRecorder recorder)
        {
            this.service = service;
            this.db = db;
            this.pipeline = pipeline;
            this.recorder = recorder;
        }

        public async Task StartAsync(CancellationToken ct)
        {
            var bots = await service.GetServicesByType<KliveBotDiscord>();
            var bot = bots is { Length: > 0 } ? bots[0] as KliveBotDiscord : null;
            if (bot == null)
            {
                await service.ServiceLog("[OmniscienceCapture] KliveBot service not found; bot feed disabled.");
                return;
            }
            // The bot service connects on its own schedule.
            int waited = 0;
            while (bot.Client == null && waited < 120_000 && !ct.IsCancellationRequested)
            {
                await Task.Delay(1000, ct);
                waited += 1000;
            }
            if (bot.Client == null)
                await service.ServiceLog("[OmniscienceCapture] KliveBot client not up after 2 minutes; the bot feed attaches as soon as it is.");

            await FollowAsync(() => bot.Client, ClientCheckInterval, ct);
        }

        internal DiscordClient? AttachedClient => Volatile.Read(ref client);

        /// <summary>Stays on whichever client is current until cancelled: KliveBot builds a new one every time it starts.</summary>
        internal async Task FollowAsync(Func<DiscordClient?> currentClient, TimeSpan checkEvery, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var current = currentClient();
                    if (current != null && !ReferenceEquals(current, AttachedClient)) Attach(current, ct);
                    await Task.Delay(checkEvery, ct);
                }
            }
            finally { Stop(); }
        }

        /// <summary>Lets go of the client and stops its backfill. Safe to call more than once.</summary>
        public void Stop()
        {
            var old = Interlocked.Exchange(ref client, null);
            if (old != null) Unsubscribe(old);
            try { Interlocked.Exchange(ref clientCts, null)?.Cancel(); } catch (ObjectDisposedException) { }
        }

        private void Attach(DiscordClient next, CancellationToken ct)
        {
            Stop();
            ct.ThrowIfCancellationRequested();
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            clientCts = lifetime;
            SessionBegan(); // the client may have been connected for a while already
            Volatile.Write(ref client, next);
            Subscribe(next);

            _ = service.ServiceLog("[OmniscienceCapture] KliveBot feed online: live events bridged into the pipeline.");

            _ = Task.Run(async () =>
            {
                try
                {
                    if (await service.BoolSettingAsync("OmniscienceKliveBotBackfill", true))
                        await BackfillAsync(Source(next), BackfillPace.Default, lifetime.Token);
                }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception ex) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] KliveBot backfill crashed"); }
            }, lifetime.Token);
        }

        private void Subscribe(DiscordClient c)
        {
            c.Ready += OnNewSession;
            c.MessageCreated += OnMessageCreated;
            c.MessageUpdated += OnMessageUpdated;
            c.MessageDeleted += OnMessageDeleted;
            c.MessageReactionAdded += OnReactionAdded;
            c.MessageReactionRemoved += OnReactionRemoved;
            c.TypingStarted += OnTypingStarted;
            c.VoiceStateUpdated += OnVoiceStateUpdated;
        }

        private void Unsubscribe(DiscordClient c)
        {
            try
            {
                c.Ready -= OnNewSession;
                c.MessageCreated -= OnMessageCreated;
                c.MessageUpdated -= OnMessageUpdated;
                c.MessageDeleted -= OnMessageDeleted;
                c.MessageReactionAdded -= OnReactionAdded;
                c.MessageReactionRemoved -= OnReactionRemoved;
                c.TypingStarted -= OnTypingStarted;
                c.VoiceStateUpdated -= OnVoiceStateUpdated;
            }
            catch (Exception ex) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] Could not detach from the old KliveBot client", false); }
        }

        // A new gateway session, not a resumed one (Discord replays what a resumed session missed):
        // whatever was sent since the last one only reaches us by paging forward.
        private Task OnNewSession(DiscordClient s, ReadyEventArgs e)
        {
            SessionBegan();
            return Task.CompletedTask;
        }

        internal void SessionBegan()
        {
            // While an earlier session is still to be caught up, what it received live must not pass for the end of the gap.
            if (newSession.CurrentCount == 0) Volatile.Write(ref connectedAtMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Volatile.Write(ref sessionBeganAt, Stopwatch.GetTimestamp());
            newSession.Release();
        }

        private async Task OnMessageCreated(DiscordClient s, MessageCreateEventArgs e)
        {
            try { await IngestBotMessage(e.Message, e.Guild); }
            catch (Exception ex) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] KliveBot message ingest failed"); }
        }

        private async Task OnMessageUpdated(DiscordClient s, MessageUpdateEventArgs e)
        {
            try
            {
                if (e.Message == null) return;
                string compositeId = DiscordNormaliser.Platform + ":" + e.Message.Id;
                recorder.RecordEdit(compositeId, e.Message.Content, e.Message.EditedTimestamp?.UtcDateTime);
                await IngestBotMessage(e.Message, e.Guild); // no-op when already stored
            }
            catch (Exception ex) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] KliveBot edit capture failed"); }
        }

        private Task OnMessageDeleted(DiscordClient s, MessageDeleteEventArgs e)
        {
            recorder.OnGatewayEvent("MESSAGE_DELETE", new JObject(
                new JProperty("id", e.Message?.Id.ToString() ?? ""),
                new JProperty("channel_id", e.Channel?.Id.ToString())));
            return Task.CompletedTask;
        }

        private Task OnReactionAdded(DiscordClient s, MessageReactionAddEventArgs e)
        {
            recorder.OnGatewayEvent("MESSAGE_REACTION_ADD", ReactionJson(e.User, e.Channel, e.Message, e.Emoji));
            return Task.CompletedTask;
        }

        private Task OnReactionRemoved(DiscordClient s, MessageReactionRemoveEventArgs e)
        {
            recorder.OnGatewayEvent("MESSAGE_REACTION_REMOVE", ReactionJson(e.User, e.Channel, e.Message, e.Emoji));
            return Task.CompletedTask;
        }

        private Task OnTypingStarted(DiscordClient s, TypingStartEventArgs e)
        {
            recorder.OnGatewayEvent("TYPING_START", new JObject(
                new JProperty("user_id", e.User?.Id.ToString()),
                new JProperty("channel_id", e.Channel?.Id.ToString()),
                new JProperty("timestamp", e.StartedAt.ToUnixTimeSeconds())));
            return Task.CompletedTask;
        }

        private Task OnVoiceStateUpdated(DiscordClient s, VoiceStateUpdateEventArgs e)
        {
            recorder.OnGatewayEvent("VOICE_STATE_UPDATE", new JObject(
                new JProperty("user_id", e.User?.Id.ToString()),
                new JProperty("channel_id", e.After?.Channel?.Id.ToString()),
                new JProperty("guild_id", e.Guild?.Id.ToString())));
            return Task.CompletedTask;
        }

        private static JObject ReactionJson(DiscordUser? user, DiscordChannel? channel, DiscordMessage? message, DiscordEmoji? emoji)
        {
            var e = new JObject(new JProperty("name", emoji?.Name ?? "?"));
            if (emoji != null && emoji.Id != 0) e["id"] = emoji.Id.ToString();
            return new JObject(
                new JProperty("user_id", user?.Id.ToString()),
                new JProperty("channel_id", channel?.Id.ToString()),
                new JProperty("message_id", message?.Id.ToString()),
                new JProperty("emoji", e));
        }

        private async Task IngestBotMessage(DiscordMessage msg, DiscordGuild? guild)
        {
            if (msg == null || msg.Author == null) return;
            string kind = msg.Channel?.IsPrivate == true
                ? (msg.Channel.Type == ChannelType.Group ? "group_dm" : "dm")
                : "guild_channel";
            var json = ToDiscordJson(msg);
            var hm = DiscordNormaliser.MessageFromJson(json, guild?.Id.ToString(), guild?.Name, kind, msg.Channel?.Name);
            await pipeline.IngestAsync(hm, CancellationToken.None);
        }

        // Rebuilds the Discord REST/gateway JSON shape from DSharpPlus entities so the
        // existing normaliser stays the single translation point.
        private static JObject ToDiscordJson(DiscordMessage m)
        {
            // DSharpPlus 4.x doesn't expose global_name; the normaliser falls back to username.
            var author = new JObject(
                new JProperty("id", m.Author.Id.ToString()),
                new JProperty("username", m.Author.Username),
                new JProperty("avatar", m.Author.AvatarHash));
            var attachments = new JArray(m.Attachments.Select(a => new JObject(
                new JProperty("url", a.Url),
                new JProperty("content_type", a.MediaType),
                new JProperty("filename", a.FileName),
                new JProperty("size", a.FileSize))));
            var mentions = new JArray(m.MentionedUsers.Where(u => u != null).Select(u => new JObject(
                new JProperty("id", u.Id.ToString()),
                new JProperty("username", u.Username),
                new JProperty("avatar", u.AvatarHash))));
            var json = new JObject(
                new JProperty("id", m.Id.ToString()),
                new JProperty("channel_id", m.ChannelId.ToString()),
                new JProperty("content", m.Content),
                new JProperty("timestamp", m.Timestamp.UtcDateTime.ToString("o")),
                new JProperty("edited_timestamp", m.EditedTimestamp?.UtcDateTime.ToString("o")),
                new JProperty("author", author),
                new JProperty("attachments", attachments),
                new JProperty("mentions", mentions));
            if (m.ReferencedMessage != null)
                json["referenced_message"] = new JObject(new JProperty("id", m.ReferencedMessage.Id.ToString()));
            return json;
        }

        // ── Backfill: catch up on what was missed, then page every readable channel backwards through history ──

        /// <summary>How long to wait: for a new session's servers to arrive, between requests, and before a pass that failed is run again.</summary>
        internal sealed record BackfillPace(TimeSpan Settle, TimeSpan Request, TimeSpan Retry, TimeSpan MaxRetry)
        {
            public static readonly BackfillPace Default = new(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1200), TimeSpan.FromMinutes(15), TimeSpan.FromHours(6));
        }

        /// <summary>One channel to read: the page after a message, and the page before one (null: the newest).</summary>
        internal sealed record Room<T>(string Name, string ConversationId, Func<ulong, Task<IReadOnlyList<T>>> After,
            Func<ulong?, Task<IReadOnlyList<T>>> Before, Func<T, HarvestedMessage> Normalise);

        /// <summary>What the bot can read now. Channels also says whether every server had arrived.</summary>
        internal sealed record RoomSource<T>(Func<List<Room<T>>> DirectMessages, Func<(List<Room<T>> Rooms, bool AllLoaded)> Channels, Func<T, ulong> IdOf);

        private RoomSource<DiscordMessage> Source(DiscordClient client) => new(
            () => OwnDirectMessages(client.CurrentUser?.Id.ToString())
                .Where(c => ulong.TryParse(c[(c.IndexOf(':') + 1)..], out _))
                .Select(c => DirectMessage(client, c, ulong.Parse(c[(c.IndexOf(':') + 1)..]))).ToList(),
            () =>
            {
                var channels = TextChannels(client, out bool allLoaded);
                return (channels.Select(c => new Room<DiscordMessage>("#" + c.Name, ConversationId(c),
                    after => c.GetMessagesAfterAsync(after, 100),
                    before => before.HasValue ? c.GetMessagesBeforeAsync(before.Value, 100) : c.GetMessagesAsync(100),
                    Normaliser(c))).ToList(), allLoaded);
            },
            m => m.Id);

        private static Room<DiscordMessage> DirectMessage(DiscordClient client, string conversationId, ulong id)
        {
            DiscordChannel? channel = null; // asked for with the first page
            async Task<DiscordChannel> OpenAsync() => channel ??= await client.GetChannelAsync(id);
            return new("a direct message", conversationId,
                async after => await (await OpenAsync()).GetMessagesAfterAsync(after, 100),
                async before => before.HasValue ? await (await OpenAsync()).GetMessagesBeforeAsync(before.Value, 100) : await (await OpenAsync()).GetMessagesAsync(100),
                m => Normaliser(channel!)(m));
        }

        /// <summary>
        /// Runs a pass after every new session until cancelled, and nothing else ends it. A pass that left something
        /// unread is run again after a while, reading only what is left.
        /// </summary>
        internal async Task BackfillAsync<T>(RoomSource<T> source, BackfillPace pace, CancellationToken ct)
        {
            var read = new HashSet<string>(); // channels caught up since the latest session began
            bool caughtUp = false;
            async Task CatchUpAsync()
            {
                caughtUp = false;
                if (await TakeSettledSessionsAsync(pace.Settle, ct)) read.Clear();
                caughtUp = await CatchUpAllAsync(source, read, pace.Request, ct);
            }

            TimeSpan retry = pace.Retry;
            while (true)
            {
                bool complete = false;
                try
                {
                    await CatchUpAsync();
                    bool walked = await WalkAllAsync(source, () => newSession.CurrentCount > 0 ? CatchUpAsync() : Task.CompletedTask, pace.Request, ct);
                    complete = caughtUp && walked;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] KliveBot backfill pass failed"); }

                bool session = true;
                if (complete)
                {
                    _ = service.ServiceLog("[OmniscienceCapture] KliveBot backfill pass complete.");
                    await newSession.WaitAsync(ct);
                }
                else
                {
                    _ = service.ServiceLog($"[OmniscienceCapture] KliveBot backfill pass left something unread; trying again within {retry.TotalMinutes:0} minutes.");
                    session = await newSession.WaitAsync(retry, ct);
                }
                if (session) newSession.Release(); // the catch-up takes it, once its servers have arrived
                retry = session ? pace.Retry : TimeSpan.FromTicks(Math.Min(retry.Ticks * 2, pace.MaxRetry.Ticks));
            }
        }

        /// <summary>
        /// Takes the sessions begun since the last catch-up; true when there were any. Discord sends a session's servers
        /// only after it has begun, so this first waits until the latest one is old enough to have them.
        /// </summary>
        private async Task<bool> TakeSettledSessionsAsync(TimeSpan settle, CancellationToken ct)
        {
            bool any = false;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                while (newSession.Wait(0)) any = true;
                var left = settle - Stopwatch.GetElapsedTime(Volatile.Read(ref sessionBeganAt));
                if (left <= TimeSpan.Zero) return any;
                await Task.Delay(left, ct);
            }
        }

        private static List<DiscordChannel> TextChannels(DiscordClient client, out bool allLoaded)
        {
            allLoaded = true;
            var channels = new List<DiscordChannel>();
            foreach (var guild in client.Guilds.Values)
            {
                if (guild.IsUnavailable) allLoaded = false;
                try
                {
                    channels.AddRange(guild.Channels.Values.Where(c =>
                        c.Type is ChannelType.Text or ChannelType.News));
                }
                catch { allLoaded = false; }
            }
            return channels;
        }

        /// <summary>Catches up every channel not in <paramref name="read"/> and adds it there. False when something has to be tried again.</summary>
        private async Task<bool> CatchUpAllAsync<T>(RoomSource<T> source, HashSet<string> read, TimeSpan pause, CancellationToken ct)
        {
            int count = 0;
            bool complete = true;
            async Task CatchUpAsync(Room<T> room, bool isDm)
            {
                ct.ThrowIfCancellationRequested();
                if (read.Contains(room.ConversationId)) return;
                try
                {
                    if (CatchUpFrom(room.ConversationId, isDm) == null) return; // costs no request
                    count += await CatchUpChannelAsync(room.ConversationId, isDm, room.After, source.IdOf, room.Normalise, pause, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (DSharpPlus.Exceptions.UnauthorizedException) { /* hidden channel */ }
                catch (DSharpPlus.Exceptions.NotFoundException) { /* deleted channel */ }
                catch (Exception ex) // a slow request ends as a cancellation too
                {
                    complete = false;
                    _ = service.ServiceLogError(ex, $"[OmniscienceCapture] KliveBot catch-up failed for {room.Name}");
                    return;
                }
                read.Add(room.ConversationId);
            }

            // Direct messages first: a bot is not told which it has, so they are the ones it has written in.
            List<Room<T>> directMessages = new();
            try { directMessages = source.DirectMessages(); }
            catch (Exception ex)
            {
                complete = false;
                _ = service.ServiceLogError(ex, "[OmniscienceCapture] KliveBot could not list its direct messages");
            }
            foreach (var room in directMessages) await CatchUpAsync(room, isDm: true);
            var (channels, allLoaded) = source.Channels();
            foreach (var room in channels) await CatchUpAsync(room, isDm: false);
            if (count > 0) _ = service.ServiceLog($"[OmniscienceCapture] KliveBot read {count} message(s) sent while it was offline.");
            return complete && allLoaded;
        }

        private static string ConversationId(DiscordChannel channel) => DiscordNormaliser.Platform + ":" + channel.Id;

        private static Func<DiscordMessage, HarvestedMessage> Normaliser(DiscordChannel channel)
        {
            string? guildId = channel.Guild?.Id.ToString();
            string? guildName = channel.Guild?.Name;
            string kind = channel.IsPrivate ? (channel.Type == ChannelType.Group ? "group_dm" : "dm") : "guild_channel";
            return m => DiscordNormaliser.MessageFromJson(ToDiscordJson(m), guildId, guildName, kind, channel.Name);
        }

        internal List<string> OwnDirectMessages(string? botUserId)
        {
            var ids = new List<string>();
            if (botUserId == null) return ids;
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT c.conversation_id FROM platform_identities i
                JOIN conversation_participants p ON p.identity_id = i.identity_id
                JOIN conversations c ON c.conversation_id = p.conversation_id
                WHERE i.platform=$p AND i.platform_user_id=$u AND c.kind='dm'";
            cmd.Parameters.AddWithValue("$p", DiscordNormaliser.Platform);
            cmd.Parameters.AddWithValue("$u", botUserId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }

        /// <summary>
        /// The message to page forward from, or null when there is nothing to catch up from: a channel never
        /// read is left to the backward walk, which starts at the newest message and records it.
        /// </summary>
        internal ulong? CatchUpFrom(string conversationId, bool isDm)
        {
            var cursor = LoadCursor(conversationId);
            if (cursor == null && !isDm) return null; // direct messages are not walked backwards, so they start without one
            if (ulong.TryParse(cursor?.Latest, out ulong latest)) return latest;
            // A cursor from before forward paging existed. Everything up to its last page is stored; what was missed
            // since lies after the newest message stored by then. Live messages received since cannot hide it.
            long readUntil = Math.Min(cursor?.SyncedAtMs ?? long.MaxValue, Volatile.Read(ref connectedAtMs));
            if (ulong.TryParse(NewestStoredBefore(conversationId, readUntil), out ulong stored)) return stored;
            if (ulong.TryParse(cursor?.Earliest, out ulong earliest)) return earliest;
            return cursor?.FullyBackfilled == true ? 0UL : null; // it was empty when it was read, so all of it is new
        }

        /// <summary>Stores everything sent after <see cref="CatchUpFrom"/>, a page at a time. Returns how many messages were read.</summary>
        internal async Task<int> CatchUpChannelAsync<T>(string conversationId, bool isDm, Func<ulong, Task<IReadOnlyList<T>>> pageAfter,
            Func<T, ulong> idOf, Func<T, HarvestedMessage> normalise, TimeSpan pause, CancellationToken ct)
        {
            if (CatchUpFrom(conversationId, isDm) is not { } after) return 0;
            var cursor = LoadCursor(conversationId);
            bool fully = cursor?.FullyBackfilled ?? false;
            // Where a first catch-up starts is worked out from what is stored. Recorded before anything can fail,
            // live messages cannot move it by the next try.
            if (cursor?.Latest == null) await SaveCursor(conversationId, earliest: null, latest: after.ToString(), fully);
            int count = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var page = await pageAfter(after);
                ulong newest = page.Count == 0 ? after : Math.Max(after, page.Max(idOf));
                await StorePageAsync(conversationId, page, normalise, earliest: null, fully, ct, latest: newest.ToString());
                count += page.Count;
                await Task.Delay(pause, ct);
                if (page.Count < 100 || newest == after) return count;
                after = newest;
            }
        }

        /// <summary>Pages every channel backwards from where its walk had got to. False when something has to be tried again.</summary>
        private async Task<bool> WalkAllAsync<T>(RoomSource<T> source, Func<Task> catchUpNewSessions, TimeSpan pause, CancellationToken ct)
        {
            bool complete = true;
            foreach (var room in source.Channels().Rooms)
            {
                ct.ThrowIfCancellationRequested();
                try { complete &= await WalkBackAsync(room, source.IdOf, catchUpNewSessions, pause, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (DSharpPlus.Exceptions.UnauthorizedException) { /* hidden channel */ }
                catch (DSharpPlus.Exceptions.NotFoundException) { /* deleted channel */ }
                catch (Exception ex)
                {
                    complete = false;
                    _ = service.ServiceLogError(ex, $"[OmniscienceCapture] KliveBot backfill failed for {room.Name}");
                }
            }
            return complete;
        }

        private async Task<bool> WalkBackAsync<T>(Room<T> room, Func<T, ulong> idOf, Func<Task> catchUpNewSessions, TimeSpan pause, CancellationToken ct)
        {
            await catchUpNewSessions();
            var cursor = LoadCursor(room.ConversationId);
            if (cursor?.FullyBackfilled == true) return true;
            // Not caught up yet. Moving a cursor with no newest message on would lose where the catch-up has to start.
            if (cursor is { Latest: null, Earliest: not null }) return false;

            ulong? before = ulong.TryParse(cursor?.Earliest, out var e) ? e : null;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                await catchUpNewSessions();
                var page = await room.Before(before);
                if (page.Count == 0)
                {
                    // Empty from the first page: the catch-up takes whatever is sent from now on.
                    await SaveCursor(room.ConversationId, before?.ToString(), before == null ? "0" : null, fully: true);
                    return true;
                }

                // The first page of a fresh walk starts at the newest message: the catch-up goes on from there.
                string? newest = before == null ? page.Max(idOf).ToString() : null;
                before = page.Min(idOf);
                await StorePageAsync(room.ConversationId, page, room.Normalise, before.Value.ToString(), fully: page.Count < 100, ct, newest);
                if (page.Count < 100) return true;
                await Task.Delay(pause, ct);
            }
        }

        /// <summary>
        /// Stores a page, then moves the cursor past it. Cancelled part way, it throws with the cursor where it was,
        /// so the next start reads the page again; the message in hand is finished first.
        /// </summary>
        internal async Task StorePageAsync<T>(string conversationId, IReadOnlyList<T> page, Func<T, HarvestedMessage> normalise,
            string? earliest, bool fully, CancellationToken ct, string? latest = null)
        {
            foreach (var m in page)
            {
                ct.ThrowIfCancellationRequested();
                try { await pipeline.IngestAsync(normalise(m), CancellationToken.None); }
                catch (Exception ex) { _ = service.ServiceLogError(ex, "[OmniscienceCapture] KliveBot backfill ingest failed"); }
            }
            await SaveCursor(conversationId, earliest, latest, fully);
        }

        private string? NewestStoredBefore(string conversationId, long beforeMs)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT platform_message_id FROM messages
                WHERE conversation_id=$c AND sent_at < $t ORDER BY sent_at DESC LIMIT 1";
            cmd.Parameters.AddWithValue("$c", conversationId);
            cmd.Parameters.AddWithValue("$t", beforeMs);
            return cmd.ExecuteScalar() as string;
        }

        private sealed record Cursor(string? Earliest, string? Latest, bool FullyBackfilled, long? SyncedAtMs);

        private Cursor? LoadCursor(string conversationId)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT earliest_message_id, latest_message_id, fully_backfilled, last_synced_at FROM ingest_cursors WHERE source_id=$s AND conversation_id=$c";
            cmd.Parameters.AddWithValue("$s", CursorSourceId);
            cmd.Parameters.AddWithValue("$c", conversationId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new Cursor(r.IsDBNull(0) ? null : r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1),
                !r.IsDBNull(2) && r.GetInt32(2) == 1, r.IsDBNull(3) ? null : r.GetInt64(3));
        }

        /// <summary>Null for either end leaves what is stored.</summary>
        private async Task SaveCursor(string conversationId, string? earliest, string? latest, bool fully)
        {
            await db.WriteLock.WaitAsync();
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO ingest_cursors(source_id, conversation_id, earliest_message_id, latest_message_id, fully_backfilled, last_synced_at)
                    VALUES($s,$c,$e,$l,$f,$t)
                    ON CONFLICT(source_id, conversation_id) DO UPDATE SET
                        earliest_message_id=COALESCE(excluded.earliest_message_id, earliest_message_id),
                        latest_message_id=COALESCE(excluded.latest_message_id, latest_message_id),
                        fully_backfilled=excluded.fully_backfilled,
                        last_synced_at=excluded.last_synced_at";
                cmd.Parameters.AddWithValue("$s", CursorSourceId);
                cmd.Parameters.AddWithValue("$c", conversationId);
                cmd.Parameters.AddWithValue("$e", (object?)earliest ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$l", (object?)latest ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$f", fully ? 1 : 0);
                cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }
    }
}
