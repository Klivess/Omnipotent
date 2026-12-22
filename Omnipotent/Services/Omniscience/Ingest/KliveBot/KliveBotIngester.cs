using DSharpPlus;
using DSharpPlus.Entities;
using DSharpPlus.EventArgs;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.Omniscience.Domain;
using Omnipotent.Services.Omniscience.Ingest.Discord;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Ingest.KliveBot
{
    /// <summary>
    /// Second Discord sensor: bridges the KliveBot DSharpPlus client into the ingest
    /// pipeline. Everything the bot can see — every message in every server it's in,
    /// DMs sent to it, reactions, typing, voice states — flows through the same
    /// normaliser and dedupe path as the user-token gateway, so overlapping coverage
    /// is free. Also runs a polite REST backfill through the bot token.
    /// Guild message *content* requires the privileged message-content intent.
    /// </summary>
    public class KliveBotIngester
    {
        private const string CursorSourceId = "klivebot";

        private readonly Omniscience service;
        private readonly OmniscienceDb db;
        private readonly IngestPipeline pipeline;
        private readonly DiscordEventRecorder recorder;
        private static readonly TimeSpan ClientCheckInterval = TimeSpan.FromSeconds(2);
        private DiscordClient? client;
        private CancellationTokenSource? clientCts; // ends with the client it was made for

        public KliveBotIngester(Omniscience service, OmniscienceDb db, IngestPipeline pipeline, DiscordEventRecorder recorder)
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
                await service.ServiceLog("[Omniscience] KliveBot service not found; bot feed disabled.");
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
                await service.ServiceLog("[Omniscience] KliveBot client not up after 2 minutes; the bot feed attaches as soon as it is.");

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
            Volatile.Write(ref client, next);
            Subscribe(next);

            _ = service.ServiceLog("[Omniscience] KliveBot feed online: live events bridged into the pipeline.");

            _ = Task.Run(async () =>
            {
                try
                {
                    if (await service.GetBoolOmniSetting("OmniscienceKliveBotBackfill", true))
                        await BackfillAsync(next, lifetime.Token);
                }
                catch (OperationCanceledException) { }
                catch (Exception ex) { _ = service.ServiceLogError(ex, "[Omniscience] KliveBot backfill crashed"); }
            }, lifetime.Token);
        }

        private void Subscribe(DiscordClient c)
        {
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
                c.MessageCreated -= OnMessageCreated;
                c.MessageUpdated -= OnMessageUpdated;
                c.MessageDeleted -= OnMessageDeleted;
                c.MessageReactionAdded -= OnReactionAdded;
                c.MessageReactionRemoved -= OnReactionRemoved;
                c.TypingStarted -= OnTypingStarted;
                c.VoiceStateUpdated -= OnVoiceStateUpdated;
            }
            catch (Exception ex) { _ = service.ServiceLogError(ex, "[Omniscience] Could not detach from the old KliveBot client", false); }
        }

        private async Task OnMessageCreated(DiscordClient s, MessageCreateEventArgs e)
        {
            try { await IngestBotMessage(e.Message, e.Guild); }
            catch (Exception ex) { _ = service.ServiceLogError(ex, "[Omniscience] KliveBot message ingest failed"); }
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
            catch (Exception ex) { _ = service.ServiceLogError(ex, "[Omniscience] KliveBot edit capture failed"); }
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

        // ── Backfill: page every readable channel backwards through history ──

        private async Task BackfillAsync(DiscordClient client, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(30), ct); // let live traffic settle first

            var channels = new List<DiscordChannel>();
            foreach (var guild in client.Guilds.Values)
            {
                try
                {
                    channels.AddRange(guild.Channels.Values.Where(c =>
                        c.Type is ChannelType.Text or ChannelType.News));
                }
                catch { }
            }

            foreach (var channel in channels)
            {
                ct.ThrowIfCancellationRequested();
                try { await BackfillChannelAsync(channel, ct); }
                catch (OperationCanceledException) { throw; }
                catch (DSharpPlus.Exceptions.UnauthorizedException) { /* hidden channel */ }
                catch (Exception ex) { _ = service.ServiceLogError(ex, $"[Omniscience] KliveBot backfill failed for #{channel.Name}"); }
            }
            await service.ServiceLog("[Omniscience] KliveBot backfill pass complete.");
        }

        private async Task BackfillChannelAsync(DiscordChannel channel, CancellationToken ct)
        {
            string conversationId = DiscordNormaliser.Platform + ":" + channel.Id;
            var (earliest, fullyBackfilled) = LoadCursor(conversationId);
            if (fullyBackfilled) return;

            ulong? before = earliest != null && ulong.TryParse(earliest, out var e) ? e : null;
            string? guildId = channel.Guild?.Id.ToString();
            string? guildName = channel.Guild?.Name;
            string kind = channel.IsPrivate ? (channel.Type == ChannelType.Group ? "group_dm" : "dm") : "guild_channel";

            while (!ct.IsCancellationRequested)
            {
                IReadOnlyList<DiscordMessage> page;
                try
                {
                    page = before.HasValue
                        ? await channel.GetMessagesBeforeAsync(before.Value, 100)
                        : await channel.GetMessagesAsync(100);
                }
                catch (DSharpPlus.Exceptions.UnauthorizedException) { return; }

                if (page.Count == 0)
                {
                    await SaveCursor(conversationId, before?.ToString(), fully: true);
                    return;
                }

                before = page.Min(m => m.Id);
                await StorePageAsync(conversationId, page,
                    m => DiscordNormaliser.MessageFromJson(ToDiscordJson(m), guildId, guildName, kind, channel.Name),
                    before.Value.ToString(), fully: page.Count < 100, ct);
                if (page.Count < 100) return;
                await Task.Delay(1200, ct); // stay polite with the REST API
            }
        }

        /// <summary>
        /// Stores a page, then moves the cursor past it. Cancelled part way, it throws with the cursor where it was,
        /// so the next start reads the page again; the message in hand is finished first.
        /// </summary>
        internal async Task StorePageAsync<T>(string conversationId, IReadOnlyList<T> page, Func<T, HarvestedMessage> normalise,
            string earliest, bool fully, CancellationToken ct)
        {
            foreach (var m in page)
            {
                ct.ThrowIfCancellationRequested();
                try { await pipeline.IngestAsync(normalise(m), CancellationToken.None); }
                catch (Exception ex) { _ = service.ServiceLogError(ex, "[Omniscience] KliveBot backfill ingest failed"); }
            }
            await SaveCursor(conversationId, earliest, fully);
        }

        private (string? earliest, bool fullyBackfilled) LoadCursor(string conversationId)
        {
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT earliest_message_id, fully_backfilled FROM ingest_cursors WHERE source_id=$s AND conversation_id=$c";
            cmd.Parameters.AddWithValue("$s", CursorSourceId);
            cmd.Parameters.AddWithValue("$c", conversationId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return (null, false);
            return (r.IsDBNull(0) ? null : r.GetString(0), !r.IsDBNull(1) && r.GetInt32(1) == 1);
        }

        private async Task SaveCursor(string conversationId, string? earliest, bool fully)
        {
            await db.WriteLock.WaitAsync();
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO ingest_cursors(source_id, conversation_id, earliest_message_id, fully_backfilled, last_synced_at)
                    VALUES($s,$c,$e,$f,$t)
                    ON CONFLICT(source_id, conversation_id) DO UPDATE SET
                        earliest_message_id=excluded.earliest_message_id,
                        fully_backfilled=excluded.fully_backfilled,
                        last_synced_at=excluded.last_synced_at";
                cmd.Parameters.AddWithValue("$s", CursorSourceId);
                cmd.Parameters.AddWithValue("$c", conversationId);
                cmd.Parameters.AddWithValue("$e", (object?)earliest ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$f", fully ? 1 : 0);
                cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }
    }
}
