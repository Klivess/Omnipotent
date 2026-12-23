using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniscienceCapture.Domain;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.OmniscienceCapture.Ingest.Discord
{
    /// <summary>
    /// Top-level Discord ingester. Owns one gateway + REST client per active harvest_source.
    /// Handles realtime MESSAGE_CREATE events and runs an opportunistic backfill on startup.
    /// </summary>
    public class DiscordIngester : IPlatformIngester
    {
        public string Platform => DiscordNormaliser.Platform;

        private readonly OmniscienceCapture service;
        private readonly OmniscienceDb db;
        private readonly IngestPipeline pipeline;
        private readonly HttpClient http;
        private readonly DiscordEventRecorder recorder;
        private readonly ConcurrentDictionary<string, RunningSource> running = new();
        // Per source, from start to removal: cancels its validation retries, gateway start and backfills.
        private readonly ConcurrentDictionary<string, CancellationTokenSource> sourceLifetimes = new();
        private CancellationTokenSource? lifetimeCts;

        private static readonly TimeSpan FirstStartRetryDelay = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan MaxStartRetryDelay = TimeSpan.FromMinutes(30);
        private static readonly TimeSpan LateFirstConnection = TimeSpan.FromSeconds(30);

        public event Func<HarvestedMessage, Task>? OnNormalisedMessage;
        public event Func<HarvestedIdentity, Task>? OnIdentityObserved;

        public DiscordIngester(OmniscienceCapture service, OmniscienceDb db, IngestPipeline pipeline, HttpClient http, DiscordEventRecorder recorder)
        {
            this.service = service;
            this.db = db;
            this.pipeline = pipeline;
            this.http = http;
            this.recorder = recorder;
        }

        public async Task StartAsync(CancellationToken ct)
        {
            lifetimeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            foreach (var src in LoadActiveSources())
            {
                _ = StartSourceAsync(src, lifetimeCts.Token);
            }
            await Task.CompletedTask;
        }

        public async Task StopAsync()
        {
            try { lifetimeCts?.Cancel(); } catch { }
            foreach (var rs in running.Values)
            {
                try { await rs.Gateway.StopAsync(); } catch { }
            }
            running.Clear();
            foreach (var key in sourceLifetimes.Keys)
                if (sourceLifetimes.TryRemove(key, out var cts)) CancelAndDispose(cts);
        }

        /// <summary>
        /// Starts a backfill for the source unless one is already running, in which case that run is
        /// asked to catch up again and no second walker is started on the same token.
        /// </summary>
        public Task RequestBackfillAsync(string sourceId, CancellationToken ct)
        {
            if (!running.TryGetValue(sourceId, out var rs))
                throw new InvalidOperationException("Source not running.");
            StartBackfill(rs, "Manual backfill", ct);
            return Task.CompletedTask;
        }

        // Single flight per source: the backfill runs on the source's own token, so removing or
        // stopping the source ends it, and any extra request joins the run already going.
        private void StartBackfill(RunningSource rs, string reason, CancellationToken extra = default)
        {
            lock (rs)
            {
                if (rs.Backfill is { IsCompleted: false })
                {
                    rs.Backfiller?.RequestCatchUp();
                    return;
                }
                if (rs.Token.IsCancellationRequested) return;
                var bf = new DiscordHistoryBackfiller(service, db, rs.Rest, pipeline, rs.Source.SourceId, rs.ConnectedAt);
                rs.Backfiller = bf;
                rs.Backfill = Task.Run(async () =>
                {
                    CancellationTokenSource? linked = null;
                    try
                    {
                        linked = CancellationTokenSource.CreateLinkedTokenSource(rs.Token, extra);
                        while (true)
                        {
                            await bf.RunAsync(linked.Token);
                            // Decided under the lock, so a request that arrives as the run ends is never dropped.
                            lock (rs)
                            {
                                if (!bf.CatchUpPending) { rs.Backfill = null; break; }
                            }
                        }
                        await service.ServiceLog($"{reason} finished for {rs.Source.Label}.");
                    }
                    catch (OperationCanceledException) when (rs.Token.IsCancellationRequested || extra.IsCancellationRequested) { }
                    catch (ObjectDisposedException) when (rs.Token.IsCancellationRequested) { }
                    catch (Exception ex) { _ = service.ServiceLogError(ex, $"{reason} failed for {rs.Source.Label}"); }
                    finally { linked?.Dispose(); }
                });
            }
        }

        private static void CancelAndDispose(CancellationTokenSource cts)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }

        public async Task<(bool ok, string? selfId, string? selfName, string? error)> AddSourceAsync(string token, string? label, CancellationToken ct)
        {
            var rest = new DiscordRestClient(http, token);
            JToken self;
            try { self = await rest.GetSelfAsync(ct); }
            catch (Exception ex) { return (false, null, null, ex.Message); }

            string id = self.Value<string>("id") ?? "";
            string username = self.Value<string>("username") ?? "";
            if (string.IsNullOrEmpty(id)) return (false, null, null, "Token did not yield a user id.");

            string sourceId = Guid.NewGuid().ToString("N");
            byte[] enc = TokenVault.Encrypt(token);
            await db.WriteLock.WaitAsync(ct);
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"INSERT INTO harvest_sources
                    (source_id, platform, label, token_encrypted, self_platform_user_id, self_username, status, added_at)
                    VALUES($id,'discord',$lbl,$tok,$sid,$sn,'active',$ts)";
                cmd.Parameters.AddWithValue("$id", sourceId);
                cmd.Parameters.AddWithValue("$lbl", (object?)label ?? username);
                cmd.Parameters.AddWithValue("$tok", enc);
                cmd.Parameters.AddWithValue("$sid", id);
                cmd.Parameters.AddWithValue("$sn", username);
                cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }

            _ = StartSourceAsync(new HarvestSourceRecord
            {
                SourceId = sourceId,
                Platform = "discord",
                Label = label ?? username,
                TokenEncrypted = enc,
                SelfPlatformUserId = id,
                SelfUsername = username,
                Status = "active",
            }, lifetimeCts?.Token ?? CancellationToken.None);

            return (true, id, username, null);
        }

        public async Task RemoveSourceAsync(string sourceId)
        {
            if (sourceLifetimes.TryRemove(sourceId, out var lifetime)) CancelAndDispose(lifetime);
            if (running.TryRemove(sourceId, out var rs))
            {
                try { await rs.Gateway.StopAsync(); } catch { }
            }
            await db.WriteLock.WaitAsync();
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM harvest_sources WHERE source_id=$id";
                cmd.Parameters.AddWithValue("$id", sourceId);
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        /// <summary>Every saved account, whatever its state, newest first. Tokens are left out.</summary>
        public List<HarvestSourceRecord> ListSources()
        {
            var list = new List<HarvestSourceRecord>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT source_id, platform, label, self_platform_user_id, self_username, status, last_status_message,
                                       added_at, last_full_sync_at, last_event_at FROM harvest_sources ORDER BY added_at DESC";
            using var r = cmd.ExecuteReader();
            DateTime? At(int i) => r.IsDBNull(i) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(i)).UtcDateTime;
            while (r.Read())
            {
                list.Add(new HarvestSourceRecord
                {
                    SourceId = r.GetString(0),
                    Platform = r.GetString(1),
                    Label = r.IsDBNull(2) ? null : r.GetString(2),
                    SelfPlatformUserId = r.IsDBNull(3) ? null : r.GetString(3),
                    SelfUsername = r.IsDBNull(4) ? null : r.GetString(4),
                    Status = r.GetString(5),
                    LastStatusMessage = r.IsDBNull(6) ? null : r.GetString(6),
                    AddedAt = At(7) ?? default,
                    LastFullSyncAt = At(8),
                    LastEventAt = At(9),
                });
            }
            return list;
        }

        /// <summary>Whether the account's connection is up, so that a backfill can be asked for.</summary>
        public bool IsRunning(string sourceId) => running.ContainsKey(sourceId);

        public List<HarvestSourceRecord> LoadActiveSources()
        {
            var list = new List<HarvestSourceRecord>();
            using var conn = db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_id, platform, label, token_encrypted, self_platform_user_id, self_username, status, last_status_message, added_at, last_full_sync_at, last_event_at FROM harvest_sources WHERE platform='discord'";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new HarvestSourceRecord
                {
                    SourceId = r.GetString(0),
                    Platform = r.GetString(1),
                    Label = r.IsDBNull(2) ? null : r.GetString(2),
                    TokenEncrypted = r.IsDBNull(3) ? null : (byte[])r.GetValue(3),
                    SelfPlatformUserId = r.IsDBNull(4) ? null : r.GetString(4),
                    SelfUsername = r.IsDBNull(5) ? null : r.GetString(5),
                    Status = r.GetString(6),
                    LastStatusMessage = r.IsDBNull(7) ? null : r.GetString(7),
                    AddedAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(8)).UtcDateTime,
                    LastFullSyncAt = r.IsDBNull(9) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(9)).UtcDateTime,
                    LastEventAt = r.IsDBNull(10) ? null : DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(10)).UtcDateTime,
                });
            }
            return list;
        }

        private async Task StartSourceAsync(HarvestSourceRecord src, CancellationToken lifetime)
        {
            var sourceCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            if (sourceLifetimes.TryRemove(src.SourceId, out var old)) CancelAndDispose(old);
            sourceLifetimes[src.SourceId] = sourceCts;
            CancellationToken ct = sourceCts.Token;
            try
            {
                string? token = TokenVault.Decrypt(src.TokenEncrypted);
                if (string.IsNullOrEmpty(token))
                {
                    await UpdateSourceStatus(src.SourceId, "unauth", "Token could not be decrypted.");
                    return;
                }
                var rest = new DiscordRestClient(http, token);

                // Validate. Only Discord refusing the token means 'unauth'; a network failure or a
                // Discord outage (often at boot) is 'failed' and retried until it clears.
                TimeSpan retryDelay = FirstStartRetryDelay;
                while (true)
                {
                    try
                    {
                        await rest.GetSelfAsync(ct);
                        break;
                    }
                    catch (HttpRequestException ex) when ((int?)ex.StatusCode is 401 or 403)
                    {
                        await UpdateSourceStatus(src.SourceId, "unauth", ex.Message);
                        return;
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        await UpdateSourceStatus(src.SourceId, "failed",
                            $"{ex.Message} (retrying in {retryDelay.TotalSeconds:0} s)");
                    }
                    await Task.Delay(retryDelay, ct);
                    retryDelay = TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxStartRetryDelay.Ticks));
                }

                var gw = CreateGateway(token);
                var rs = new RunningSource { Source = src, Rest = rest, Gateway = gw, Token = ct };
                running[src.SourceId] = rs;
                // Removed while validating: RemoveSourceAsync may have looked for this entry before it existed.
                if (ct.IsCancellationRequested) { ForgetRunning(src.SourceId, rs); return; }

                // Live events
                gw.OnDispatch += (eventName, payload) =>
                {
                    _ = OnDispatchAsync(src.SourceId, eventName, payload);
                };
                gw.OnError += ex => { _ = service.ServiceLogError(ex, $"Gateway error on source {src.Label}"); };
                gw.OnFatalClose += (code, reason) =>
                {
                    rs.Ended = true;
                    // Off the socket's own callback: stopping the gateway waits for it.
                    _ = Task.Run(() => EndSourceAsync(rs, sourceCts, code, reason));
                };

                try { await gw.StartAsync(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested) { await UpdateSourceStatus(src.SourceId, "failed", ex.Message); return; }
                if (ct.IsCancellationRequested)
                {
                    ForgetRunning(src.SourceId, rs);
                    try { await gw.StopAsync(); } catch { }
                    return;
                }

                // Discord may have refused the token by now: that status stands.
                await UpdateSourceStatus(src.SourceId, "active", null, unless: () => rs.Ended);
                if (rs.Ended) return;

                // Kick off backfill in background: it first catches up on what was missed while down.
                StartBackfill(rs, "Discord backfill");
            }
            catch (Exception) when (ct.IsCancellationRequested) { }
            catch (Exception ex) { _ = service.ServiceLogError(ex, $"Discord source {src.Label} could not start"); }
        }

        /// <summary>Discord closed the source's connection for good (see <see cref="DiscordGateway.OnFatalClose"/>): stop it and say so on the source.</summary>
        private async Task EndSourceAsync(RunningSource rs, CancellationTokenSource sourceCts, int code, string reason)
        {
            string sourceId = rs.Source.SourceId;
            try
            {
                if (sourceLifetimes.TryRemove(new KeyValuePair<string, CancellationTokenSource>(sourceId, sourceCts))) CancelAndDispose(sourceCts);
                ForgetRunning(sourceId, rs);
                string closed = $"Discord closed the connection ({code}{(reason.Length > 0 ? " " + reason : "")})";
                string message = code == 4004 ? closed + ": it no longer accepts this token. Add the source again with a new one." : closed + " and will not take it again.";
                await UpdateSourceStatus(sourceId, code == 4004 ? "unauth" : "failed", message);
                _ = service.ServiceLogError($"Discord source {rs.Source.Label} stopped. {message}");
                await rs.Gateway.StopAsync();
            }
            catch (Exception ex) { _ = service.ServiceLogError(ex, $"Stopping Discord source {rs.Source.Label} failed"); }
        }

        /// <summary>Replaced in tests with one that connects to a local server.</summary>
        internal Func<string, DiscordGateway> CreateGateway { get; set; } = token => new DiscordGateway(token);

        private void ForgetRunning(string sourceId, RunningSource rs) =>
            running.TryRemove(new KeyValuePair<string, RunningSource>(sourceId, rs));

        private async Task OnDispatchAsync(string sourceId, string eventName, JObject payload)
        {
            if (!running.TryGetValue(sourceId, out var rs)) return;
            try
            {
                switch (eventName)
                {
                    case "READY":
                    {
                        // Every connection after the first is a reconnect (the gateway never resumes):
                        // whatever was sent in between only reaches us by paging forward. So does what was
                        // sent before a first connection that only came up after the startup catch-up.
                        RememberPrivateChannels(rs, payload["private_channels"] as JArray);
                        if (Interlocked.Increment(ref rs.ReadyCount) > 1 || DateTime.UtcNow - rs.ConnectedAt > LateFirstConnection)
                            StartBackfill(rs, "Discord catch-up after reconnect");
                        break;
                    }
                    case "CHANNEL_CREATE":
                        RememberPrivateChannels(rs, new JArray(payload));
                        break;
                    case "MESSAGE_CREATE":
                    {
                        string? guildId = payload.Value<string>("guild_id");
                        string? guildName = null;
                        string convKind = ConversationKind(rs, payload, guildId);
                        var hm = DiscordNormaliser.MessageFromJson(payload, guildId, guildName, convKind, null);
                        await pipeline.IngestAsync(hm, CancellationToken.None);
                        if (OnNormalisedMessage != null) await OnNormalisedMessage(hm);
                        await UpdateLastEvent(sourceId);
                        break;
                    }
                    case "MESSAGE_UPDATE":
                    {
                        // Edits on stored messages become message_edits rows (self-censorship
                        // signal); unseen messages fall through to a normal ingest.
                        string? pmid = payload.Value<string>("id");
                        if (string.IsNullOrEmpty(pmid)) break;
                        string compositeId = DiscordNormaliser.Platform + ":" + pmid;
                        if (MessageExists(compositeId))
                        {
                            recorder.RecordEdit(compositeId, payload.Value<string>("content"),
                                DiscordNormaliser.ParseTimestamp(payload.Value<string>("edited_timestamp")));
                        }
                        else
                        {
                            string? guildId = payload.Value<string>("guild_id");
                            string convKind = ConversationKind(rs, payload, guildId);
                            var hm = DiscordNormaliser.MessageFromJson(payload, guildId, null, convKind, null);
                            await pipeline.IngestAsync(hm, CancellationToken.None);
                        }
                        await UpdateLastEvent(sourceId);
                        break;
                    }
                    case "PRESENCE_UPDATE":
                    {
                        var u = payload["user"] as JObject;
                        if (u != null && OnIdentityObserved != null)
                            await OnIdentityObserved(DiscordNormaliser.IdentityFromJson(u));
                        recorder.OnGatewayEvent(eventName, payload);
                        break;
                    }
                    case "TYPING_START":
                    case "MESSAGE_REACTION_ADD":
                    case "MESSAGE_REACTION_REMOVE":
                    case "VOICE_STATE_UPDATE":
                    case "MESSAGE_DELETE":
                    case "GUILD_MEMBER_UPDATE":
                        recorder.OnGatewayEvent(eventName, payload);
                        break;
                }
            }
            catch (Exception ex) { _ = service.ServiceLogError(ex, $"Failed to handle {eventName}"); }
        }

        // A message without guild_id is a DM or a group DM; only the channel's type tells which.
        private static string ConversationKind(RunningSource rs, JObject payload, string? guildId)
        {
            if (guildId != null) return "guild_channel";
            int? type = payload.Value<int?>("channel_type");
            if (type == null && payload.Value<string>("channel_id") is string channelId &&
                rs.PrivateChannelTypes.TryGetValue(channelId, out int known))
                type = known;
            return type == 3 ? "group_dm" : "dm";
        }

        private static void RememberPrivateChannels(RunningSource rs, JArray? channels)
        {
            if (channels == null) return;
            foreach (var ch in channels.OfType<JObject>())
            {
                string? id = ch.Value<string>("id");
                int? type = ch.Value<int?>("type");
                if (!string.IsNullOrEmpty(id) && type is 1 or 3) rs.PrivateChannelTypes[id] = type.Value;
            }
        }

        private bool MessageExists(string compositeMessageId)
        {
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM messages WHERE message_id=$id LIMIT 1";
                cmd.Parameters.AddWithValue("$id", compositeMessageId);
                return cmd.ExecuteScalar() != null;
            }
            catch { return false; }
        }

        private async Task UpdateSourceStatus(string sourceId, string status, string? msg, Func<bool>? unless = null)
        {
            await db.WriteLock.WaitAsync();
            try
            {
                if (unless?.Invoke() == true) return;
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE harvest_sources SET status=$s, last_status_message=$m WHERE source_id=$id";
                cmd.Parameters.AddWithValue("$s", status);
                cmd.Parameters.AddWithValue("$m", (object?)msg ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$id", sourceId);
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        private async Task UpdateLastEvent(string sourceId)
        {
            await db.WriteLock.WaitAsync();
            try
            {
                using var conn = db.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE harvest_sources SET last_event_at=$ts WHERE source_id=$id";
                cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                cmd.Parameters.AddWithValue("$id", sourceId);
                cmd.ExecuteNonQuery();
            }
            finally { db.WriteLock.Release(); }
        }

        private class RunningSource
        {
            public HarvestSourceRecord Source { get; set; } = new();
            public DiscordRestClient Rest { get; set; } = null!;
            public DiscordGateway Gateway { get; set; } = null!;
            public CancellationToken Token { get; set; }
            public DateTime ConnectedAt { get; } = DateTime.UtcNow;
            public Task? Backfill { get; set; }
            public DiscordHistoryBackfiller? Backfiller { get; set; }
            public int ReadyCount;
            /// <summary>Discord closed it for good.</summary>
            public volatile bool Ended;
            public ConcurrentDictionary<string, int> PrivateChannelTypes { get; } = new();
        }
    }
}
