using Newtonsoft.Json;
using Omnipotent.Services.KliveAPI;
using Omnipotent.Services.KliveAgent.Models;
using System.Globalization;
using System.Net;
using System.Text;
using static Omnipotent.Profiles.KMProfileManager;
using Omnipotent.Services.ServiceTools;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.KliveAgent
{
#pragma warning disable CS4014
    public class KliveAgentRoutes
    {
        private const long MaxBufferedRequestBytes = 256 * 1024;
        private readonly KliveAgent service;

        public KliveAgentRoutes(KliveAgent service)
        {
            this.service = service;
        }

        public async Task RegisterRoutes()
        {
            await RegisterStatusRoute();
            await RegisterChatRoutes();
            await RegisterAttachmentRoutes();
            await RegisterCapabilityRoutes();
            await RegisterConversationRoutes();
            await RegisterTaskRoutes();
            await RegisterLongTermJobRoutes();
            await RegisterNotificationRoutes();
            await RegisterMemoryRoutes();
            await RegisterStatsRoutes();
            await RegisterV2Routes();
            await RegisterIndexRoutes();
            await RegisterServiceToolRoutes();
            // In the background: it waits for KliveAPI itself, which must never hold up the HTTP routes.
            _ = RegisterTalkRouteAsync();
        }

        // ── Talk mode (spoken conversation) ──

        /// <summary>
        /// /kliveagent/voice — one WebSocket per spoken conversation (talk mode on OpenAI's GPT-Live: the
        /// browser's WebRTC offer goes up it, the answer and KliveAgent's progress come down). Registered on
        /// the typed KliveAPI rather than through reflection (which fails silently and partially). KliveAPI
        /// resolves the ?authorization= credential and enforces chat.use before upgrading; the handler
        /// checks it again against the profile it was handed.
        ///
        /// /kliveagent/talk was the AIRouter Whisper/Kokoro protocol. It stays registered only to tell a page
        /// still running the old build to reload, with a close code that page stops on rather than retries.
        /// </summary>
        private async Task RegisterTalkRouteAsync()
        {
            try
            {
                Omnipotent.Services.KliveAPI.KliveAPI? api = null;
                DateTime deadline = DateTime.UtcNow.AddSeconds(60);
                while (api == null)
                {
                    api = service.GetActiveServices().OfType<Omnipotent.Services.KliveAPI.KliveAPI>().FirstOrDefault();
                    if (api != null) break;
                    if (DateTime.UtcNow >= deadline)
                    {
                        await service.ServiceLog("[KliveAgent] KliveAPI did not start within 60s; talk mode is unavailable.");
                        return;
                    }
                    await Task.Delay(250);
                }

                await api.CreateWebSocketRoute("/kliveagent/voice", async (context, socket, query, user) =>
                {
                    if (user == null || !AccessEvaluator.Can(user, KliveAgentPerms.ChatUse))
                    {
                        try { await socket.CloseAsync((System.Net.WebSockets.WebSocketCloseStatus)4003, "Unauthorized", CancellationToken.None); } catch { }
                        return;
                    }
                    string? credential = context.Request.Headers["Authorization"];
                    if (string.IsNullOrWhiteSpace(credential)) credential = query["authorization"];
                    using var stopWatch = new CancellationTokenSource();
                    var watch = WatchVoiceAccessAsync(socket, credential, stopWatch.Token);
                    try { await service.RunVoiceSessionAsync(socket, query, user.Name); }
                    finally
                    {
                        stopWatch.Cancel();
                        try { await watch; } catch { }
                    }
                }, KliveAgentPerms.ChatUse);

                await api.CreateWebSocketRoute("/kliveagent/talk", async (context, socket, query, user) =>
                {
                    try
                    {
                        await socket.CloseAsync((System.Net.WebSockets.WebSocketCloseStatus)4403,
                            "Talk mode now runs on GPT-Live: reload the page.", CancellationToken.None);
                    }
                    catch { }
                }, KliveAgentPerms.ChatUse);
            }
            catch (Exception ex)
            {
                await service.ServiceLogError(ex, "[KliveAgent] Failed to register the talk route.");
            }
        }

        /// <summary>
        /// chat.use is checked once, at the upgrade, but a talk session can run for a long time and every
        /// spoken turn starts a full agent run. While the socket is open the caller's credential is
        /// re-resolved every 15 s: once the session is revoked or expired, the profile is gone, or it has
        /// lost chat.use, the socket is dropped, which ends the voice session and its live model session.
        /// </summary>
        private async Task WatchVoiceAccessAsync(System.Net.WebSockets.WebSocket socket, string? credential, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), ct);
                    if (socket.State != System.Net.WebSockets.WebSocketState.Open) return;
                    var profiles = service.GetActiveServices().OfType<Omnipotent.Profiles.KMProfileManager>().FirstOrDefault();
                    if (profiles == null || !profiles.IsLoaded) continue; // can't judge right now; never drop on that
                    // touch: false, or the check would itself keep extending the session it is checking.
                    var auth = profiles.Authenticate(credential, touch: false);
                    if (auth.Profile != null && AccessEvaluator.Can(auth.Profile, KliveAgentPerms.ChatUse)) continue;

                    await service.ServiceLog($"[KliveAgent] Talk session closed: {(auth.Profile == null ? "its sign-in is no longer valid" : auth.Profile.Name + " no longer has chat access")}.");
                    try { socket.Abort(); } catch { }
                    return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                await service.ServiceLogError(ex, "[KliveAgent] Talk access check failed.", false);
            }
        }

        private async Task CreateRoute(string path, Func<global::Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler, HttpMethod method, PermissionDef permission)
        {
            await service.CreateBufferedAPIRoute(path, async (req) =>
            {
                if (!service.TryGetApiAvailability(out var statusCode, out var message))
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { success = false, error = message }),
                        code: statusCode);
                    return;
                }

                await handler(req);
            }, method, permission, MaxBufferedRequestBytes);
        }

        /// <summary>Durable reads and control commands must remain available while the model is
        /// warming up, disabled, or failed. Authentication/authorization is still enforced by KliveAPI.</summary>
        private async Task CreateDurableRoute(
            string path,
            Func<global::Omnipotent.Services.KliveAPI.KliveAPI.UserRequest, Task> handler,
            HttpMethod method,
            PermissionDef permission)
        {
            await service.CreateBufferedAPIRoute(path, async req =>
            {
                if (!service.TryGetDurableApiAvailability(out var statusCode, out var message))
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { success = false, error = message }),
                        code: statusCode);
                    return;
                }
                await handler(req);
            }, method, permission, MaxBufferedRequestBytes);
        }

        // ── Setup status (for the website's loading bar) ──
        // Deliberately NOT wrapped in CreateRoute: that helper returns an error while the agent is still
        // warming up, but THIS endpoint must answer during warmup so the page can show setup progress.

        private async Task RegisterStatusRoute()
        {
            await service.CreateAPIRoute("/kliveagent/status", async (req) =>
            {
                // Live in-memory state. Marked here rather than by a cache-busting query on the site,
                // which made every poll a new URL and so a new CORS preflight.
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live agent start-up state");
                var (ready, state, progress, message) = service.GetInitializationStatus();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { ready, state, progress, message,
                    codebase = service.GetCodebaseInitializationStatus(),
                    reindex = lastReindex,
                    // The two rolling checks (scripts failing more than usual, provider slow right now), on
                    // the route the page already polls. Null until the statistics have loaded.
                    health = service.Stats?.BuildWatch() }));
            }, HttpMethod.Get, KliveAgentPerms.StatusView);
        }

        // ── Chat ──

        private async Task RegisterChatRoutes()
        {
            await CreateRoute("/kliveagent/chat", async (req) =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<AgentChatRequest>(req.userMessageContent);
                    if (body != null) body.AttachmentIds ??= new();
                    if (body == null || (string.IsNullOrWhiteSpace(body.Message) && body.AttachmentIds.Count == 0))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Message is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }
                    if ((body.Message?.Length ?? 0) > 200_000)
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Message is too large (maximum 200,000 characters)." }),
                            code: HttpStatusCode.RequestEntityTooLarge);
                        return;
                    }

                    string conversationId = body.ConversationId ?? Guid.NewGuid().ToString("N");
                    await service.PinConversationEngineAsync(conversationId, body.Engine);
                    var attachments = service.Attachments.Resolve(conversationId, body.AttachmentIds);
                    var response = await service.QueueIncomingApiMessageAsync(
                        string.IsNullOrWhiteSpace(body.Message) ? "Please inspect the attached files." : body.Message,
                        conversationId,
                        req.user?.Name ?? "API",
                        body.ClientMessageId, attachments);
                    // A retried message replays the stored turn, which may predate the secret guard.
                    service.SecretGuard.MaskResponse(response);

                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(response),
                        code: response.IsPending ? HttpStatusCode.Accepted
                            : response.Success ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
                }
                catch (ArgumentException ex)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = ex.Message }), code: HttpStatusCode.BadRequest);
                }
                catch (FileNotFoundException ex)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = ex.Message }), code: HttpStatusCode.BadRequest);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);

            await CreateDurableRoute("/kliveagent/chat/pending", async (req) =>
            {
                try
                {
                    string requestId = req.userParameters["requestId"];
                    string conversationId = req.userParameters["conversationId"];
                    if (string.IsNullOrWhiteSpace(requestId) && string.IsNullOrWhiteSpace(conversationId))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "requestId or conversationId is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    long.TryParse(req.userParameters["afterSequence"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long afterSequence);
                    int.TryParse(req.userParameters["waitMs"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int waitMs);
                    var pendingResponse = !string.IsNullOrWhiteSpace(requestId)
                        ? await service.WaitForPendingApiResponseAsync(requestId, afterSequence, Math.Clamp(waitMs, 0, 20_000))
                        : service.GetLatestConversationRun(conversationId);
                    if (pendingResponse == null)
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Pending response not found." }),
                            code: HttpStatusCode.NotFound);
                        return;
                    }

                    bool reveal = req.Can(AccountsPerms.SecretsReveal);
                    var view = service.RevealRunForKlives(pendingResponse, reveal)!;
                    // A requestId poll is the page's long-poll, merged into its last copy: leave out what it holds.
                    // activity=append: the page appends activity at activityFrom instead of replacing it.
                    bool appendActivity = string.Equals(req.userParameters["activity"], "append", StringComparison.OrdinalIgnoreCase);
                    var trimmed = string.IsNullOrWhiteSpace(requestId)
                        ? new KliveAgentRunTrimmer.Trimmed(Array.Empty<string>(), null)
                        : service.RunTrimmer.Trim(view, requestId + (reveal ? "|reveal" : "|masked"), afterSequence, appendActivity);
                    var headers = new WebHeaderCollection
                    {
                        ["Cache-Control"] = "no-store",
                        ["X-Klive-Pending-Wait"] = "supported"
                    };
                    if (trimmed.Omitted.Count > 0) headers["X-Klive-Pending-Unchanged"] = string.Join(",", trimmed.Omitted);
                    string body;
                    if (trimmed.ActivityFrom is int activityFrom)
                    {
                        // In the body, not a header: a credentialed cross-origin page cannot read a header exposed by "*".
                        var json = Newtonsoft.Json.Linq.JObject.FromObject(view);
                        json["activityFrom"] = activityFrom;
                        body = json.ToString(Formatting.None);
                    }
                    else body = JsonConvert.SerializeObject(view);
                    await req.ReturnResponse(body, headers: headers);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            // Reconciliation endpoint: the browser can always rediscover work after a reload, across
            // tabs, or after losing the original POST response. No localStorage request ID is required.
            await CreateDurableRoute("/kliveagent/chat/runs", async (req) =>
            {
                try
                {
                    string conversationId = req.userParameters["conversationId"];
                    if (!string.IsNullOrWhiteSpace(conversationId)
                        && !KliveAgent.IsSafeIdentifier(conversationId))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Invalid conversationId." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }
                    bool includeCompleted = !string.Equals(
                        req.userParameters["includeCompleted"], "false", StringComparison.OrdinalIgnoreCase);
                    bool reveal = req.Can(AccountsPerms.SecretsReveal);
                    var runs = service.GetPendingApiResponses(conversationId, includeCompleted)
                        .Select(run => service.RevealRunForKlives(run, reveal))
                        .ToList();
                    await req.ReturnResponse(JsonConvert.SerializeObject(runs), headers: NoStore());
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateRoute("/kliveagent/chat/steer", async (req) =>
            {
                try
                {
                    Newtonsoft.Json.Linq.JObject? body = KliveAgentBody.TryParseBody(req.userMessageContent, out string? bodyError);
                    if (bodyError != null)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { error = bodyError }), code: HttpStatusCode.BadRequest);
                        return;
                    }
                    if (!KliveAgentBody.TryReadString(body, "requestId", out string? requestId, out string? readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (!KliveAgentBody.TryReadString(body, "message", out string? message, out readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (!KliveAgentBody.TryReadString(body, "clientMessageId", out string? clientMessageId, out readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(message))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "requestId and message are required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }
                    if (message.Length > 200_000)
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Message is too large." }),
                            code: HttpStatusCode.RequestEntityTooLarge);
                        return;
                    }

                    var result = await service.SteerPendingApiResponseAsync(
                        requestId, message, req.user?.Name ?? "API", clientMessageId);
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(result),
                        code: result.Accepted ? HttpStatusCode.Accepted : HttpStatusCode.Conflict);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = ex.Message }),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);

            // Manual Stop: cancel a running message. The run unwinds (LLM call, agent loop, any running
            // script) and resolves to a truthful partial answer.
            await CreateDurableRoute("/kliveagent/chat/cancel", async (req) =>
            {
                try
                {
                    Newtonsoft.Json.Linq.JObject? body = KliveAgentBody.TryParseBody(req.userMessageContent, out string? bodyError);
                    if (bodyError != null)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { error = bodyError }), code: HttpStatusCode.BadRequest);
                        return;
                    }
                    if (!KliveAgentBody.TryReadString(body, "requestId", out string? requestId, out string? readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (string.IsNullOrWhiteSpace(requestId))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "requestId is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    var cancelled = service.CancelPendingApiResponse(requestId);
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = cancelled }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = ex.Message }),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);

            // Approve/deny a pending computer-use action (the website's inline Approve/Deny buttons).
            // Unblocks the waiting action via HostControlManager's ApprovalBroker.
            await CreateDurableRoute("/kliveagent/chat/approve", async (req) =>
            {
                try
                {
                    Newtonsoft.Json.Linq.JObject? body = KliveAgentBody.TryParseBody(req.userMessageContent, out string? bodyError);
                    if (bodyError != null)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { error = bodyError }), code: HttpStatusCode.BadRequest);
                        return;
                    }
                    if (!KliveAgentBody.TryReadString(body, "approvalId", out string? approvalId, out string? readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (!KliveAgentBody.TryReadBool(body, "approved", out bool approved, out readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (string.IsNullOrWhiteSpace(approvalId))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "approvalId is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    var resolved = await service.SubmitApprovalAsync(approvalId, approved);
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = resolved }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = ex.Message }),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);

            // Hand KliveAgent's desktop back after a takeover (the "Done — continue" button), or decline
            // it. The waiting request_human call resumes immediately either way.
            await CreateDurableRoute("/kliveagent/chat/handoff/resolve", async (req) =>
            {
                try
                {
                    Newtonsoft.Json.Linq.JObject? body = KliveAgentBody.TryParseBody(req.userMessageContent, out string? bodyError);
                    if (bodyError != null)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { error = bodyError }), code: HttpStatusCode.BadRequest);
                        return;
                    }
                    if (!KliveAgentBody.TryReadString(body, "approvalId", out string? approvalId, out string? readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (!KliveAgentBody.TryReadString(body, "outcome", out string? outcome, out readError)) { await req.ReturnResponse(JsonConvert.SerializeObject(new { error = readError }), code: HttpStatusCode.BadRequest); return; }
                    if (outcome == null) outcome = "done";
                    if (string.IsNullOrWhiteSpace(approvalId))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "approvalId is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }
                    bool resolved = service.Computer.ResolveHandoff(approvalId, outcome);
                    // A host-desktop takeover (HostControl) is resolved through its own broker.
                    if (!resolved) resolved = await service.SubmitApprovalAsync(approvalId, outcome != "cancel");
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = resolved }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = ex.Message }),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);

            // Which computer KliveAgent uses and, for its own desktop, the container to stream — so the
            // page can show it live even before (or between) runs.
            await CreateDurableRoute("/kliveagent/computer", async (req) =>
            {
                // The settings read below are tracked, the computer's live state is not: never cache it.
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live computer state");
                try
                {
                    string setting = await service.GetDropdownOmniSetting("KliveAgent_ComputerTarget",
                        KliveAgentRunSettings.ComputerTargetAuto, KliveAgentRunSettings.ComputerTargets);
                    bool enabled = await service.GetBoolOmniSetting("KliveAgent_ComputerUseEnabled", defaultValue: true);
                    await req.ReturnResponse(JsonConvert.SerializeObject(new
                    {
                        enabled,
                        computer = enabled ? service.Computer.Describe(setting) : null,
                    }), headers: NoStore());
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.StatusView);
        }

        private async Task RegisterAttachmentRoutes()
        {
            await service.CreateStreamingAPIRoute("/kliveagent/attachments/upload", async req =>
            {
                if (!service.TryGetApiAvailability(out var code, out var availability))
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = availability }), code: code);
                    return;
                }
                try
                {
                    string conversationId = req.userParameters["conversationId"];
                    string name = req.userParameters["name"];
                    string mimeType = req.userParameters["contentType"] ?? "application/octet-stream";
                    var attachment = await service.Attachments.SaveAsync(conversationId, name, mimeType,
                        req.RequestBodyStream);
                    await req.ReturnResponse(JsonConvert.SerializeObject(attachment));
                }
                catch (Omnipotent.Services.KliveAPI.KliveAPI.RequestBodyTooLargeException)
                {
                    throw;
                }
                catch (ArgumentException ex)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = ex.Message }), code: HttpStatusCode.BadRequest);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new ErrorInformation(ex)), code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Put, KliveAgentPerms.ChatUse, KliveAgentAttachments.MaxFileBytes);

            await CreateDurableRoute("/kliveagent/attachments/download", async req =>
            {
                try
                {
                    var attachment = service.Attachments.Get(req.userParameters["conversationId"], req.userParameters["id"]);
                    string asciiName = new string(attachment.Name.Select(c => c >= ' ' && c <= '~' && c != '"' && c != '\\' ? c : '_').ToArray());
                    var headers = new WebHeaderCollection
                    {
                        ["Content-Disposition"] = $"attachment; filename=\"{asciiName}\"; filename*=UTF-8''{Uri.EscapeDataString(attachment.Name)}",
                        ["X-Content-Type-Options"] = "nosniff",
                    };
                    await using var source = File.OpenRead(service.Attachments.PathFor(attachment));
                    await using var destination = req.PrepareStreamResponse("application/octet-stream", source.Length, headers: headers);
                    await source.CopyToAsync(destination);
                }
                catch (FileNotFoundException)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = "Attachment not found." }), code: HttpStatusCode.NotFound);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new ErrorInformation(ex)), code: HttpStatusCode.BadRequest);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);
        }

        private async Task RegisterCapabilityRoutes()
        {
            await CreateRoute("/kliveagent/capabilities", async (req) =>
            {
                try
                {
                    var category = req.userParameters["category"];
                    var capabilities = service.GetCapabilities(category);
                    await req.ReturnResponse(JsonConvert.SerializeObject(capabilities), "application/json");
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateRoute("/kliveagent/capabilities/execute", async (req) =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<AgentCapabilityInvocationRequest>(req.userMessageContent);
                    if (body == null || string.IsNullOrWhiteSpace(body.Capability))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "capability is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    var context = new AgentCapabilityInvocationContext
                    {
                        ConversationId = req.userParameters["conversationId"],
                        SenderName = req.user?.Name ?? "API",
                        SourceChannel = AgentSourceChannel.API,
                        Confirmed = body.Confirmed,
                        HasElevatedPermissions = AccessEvaluator.Can(req.user, KliveAgentPerms.CapabilitiesElevated)
                    };

                    // Published capabilities are service operations that skip those services' own route
                    // permissions, so anything beyond a read (Moderate = mutating, Dangerous = destructive)
                    // needs capabilities.elevated; capabilities.execute alone runs Safe ones only.
                    var definition = service.GetCapabilities()
                        .FirstOrDefault(c => c.Name.Equals(body.Capability, StringComparison.OrdinalIgnoreCase));
                    if (definition != null && definition.PermissionTier != AgentCapabilityPermissionTier.Safe && !context.HasElevatedPermissions)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new AgentCapabilityInvocationResult
                        {
                            Capability = definition.Name,
                            Success = false,
                            Message = $"'{definition.DisplayName}' changes data ({definition.PermissionTier}); running it needs the 'Run elevated capabilities' permission.",
                            ErrorMessage = "ELEVATED_PERMISSION_REQUIRED",
                            PermissionTier = definition.PermissionTier
                        }), code: HttpStatusCode.Forbidden);
                        return;
                    }

                    var result = await service.ExecuteCapabilityAsync(body, context);
                    var responseCode = result.RequiresConfirmation && !result.Success
                        ? HttpStatusCode.Conflict
                        : result.Success
                            ? HttpStatusCode.OK
                            : HttpStatusCode.BadRequest;

                    await req.ReturnResponse(JsonConvert.SerializeObject(result), code: responseCode);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.CapabilitiesExecute);
        }

        // ── Conversations ──

        private async Task RegisterConversationRoutes()
        {
            await CreateDurableRoute("/kliveagent/conversations", async (req) =>
            {
                try
                {
                    var conversations = service.GetConversationSummaries();
                    await req.ReturnResponse(JsonConvert.SerializeObject(conversations));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateDurableRoute("/kliveagent/conversations/get", async (req) =>
            {
                try
                {
                    var id = req.userParameters["id"];
                    if (string.IsNullOrEmpty(id))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "id parameter is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    // One that was slow to read at start-up is read now rather than reported missing.
                    try { await service.EnsureConversationLoadedAsync(id); } catch (IOException) { }
                    var conversation = service.GetConversation(id);
                    if (conversation == null)
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Conversation not found." }),
                            code: HttpStatusCode.NotFound);
                        return;
                    }

                    // Requested credentials appear as {account:...} references in the stored reply and
                    // are resolved only here, and only for a caller who may reveal account secrets:
                    // this route needs just kliveagent.history.read.
                    await req.ReturnResponse(JsonConvert.SerializeObject(service.RevealConversationForKlives(conversation, req.Can(AccountsPerms.SecretsReveal))),
                        headers: NoStore());
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);
        }

        // ── Background Tasks ──

        private async Task RegisterTaskRoutes()
        {
            await CreateRoute("/kliveagent/tasks", async (req) =>
            {
                try
                {
                    var tasks = service.BackgroundTasks.GetAllTasks();
                    await req.ReturnResponse(JsonConvert.SerializeObject(tasks));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateRoute("/kliveagent/tasks/cancel", async (req) =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent);
                    string taskId = body?.taskId;
                    if (string.IsNullOrEmpty(taskId))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "taskId is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    var cancelled = service.BackgroundTasks.CancelTask(taskId);
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = cancelled }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.JobsManage);
        }

        // ── Memories ──

        private async Task RegisterLongTermJobRoutes()
        {
            await CreateDurableRoute("/kliveagent/jobs", async req =>
            {
                bool activeOnly = string.Equals(
                    req.userParameters["activeOnly"], "true", StringComparison.OrdinalIgnoreCase);
                int? limit = ParseOptionalLimit(req.userParameters["limit"]);
                await req.ReturnResponse(JsonConvert.SerializeObject(
                    service.GetLongTermJobs(activeOnly, limit)));
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            // What the agent will do on its own later: the tasks it scheduled for itself (schedule_task).
            await CreateDurableRoute("/kliveagent/schedule", async req =>
            {
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live scheduled tasks");
                var scheduler = service.Scheduler;
                await req.ReturnResponse(JsonConvert.SerializeObject(scheduler == null
                    ? new { active = Array.Empty<object>(), recent = Array.Empty<object>(), maxActive = 0 }
                    : scheduler.Snapshot()), headers: NoStore());
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateDurableRoute("/kliveagent/schedule/cancel", async req =>
            {
                var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent);
                string id = body?.id;
                var scheduler = service.Scheduler;
                bool cancelled = scheduler != null && await scheduler.CancelByIdAsync(id ?? "", req.user?.Name ?? "the website");
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = cancelled }),
                    code: cancelled ? HttpStatusCode.OK : HttpStatusCode.Conflict);
            }, HttpMethod.Post, KliveAgentPerms.JobsManage);

            await CreateDurableRoute("/kliveagent/jobs/get", async req =>
            {
                string jobId = req.userParameters["jobId"];
                var job = service.GetLongTermJob(jobId);
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(job ?? (object)new { error = "Job not found." }),
                    code: job == null ? HttpStatusCode.NotFound : HttpStatusCode.OK);
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateDurableRoute("/kliveagent/jobs/create", async req =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<AgentLongTermJobRequest>(req.userMessageContent);
                    if (body == null || string.IsNullOrWhiteSpace(body.Goal))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "goal is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }
                    var job = await service.CreateLongTermJobAsync(body);
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(job),
                        code: HttpStatusCode.Accepted);
                }
                catch (ArgumentException ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = ex.Message }),
                        code: HttpStatusCode.BadRequest);
                }
                catch (InvalidOperationException ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = ex.Message }),
                        code: HttpStatusCode.ServiceUnavailable);
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.JobsManage);

            await CreateDurableRoute("/kliveagent/jobs/steer", async req =>
            {
                var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent);
                string jobId = body?.jobId;
                string message = body?.message;
                if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(message))
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new { error = "jobId and message are required." }),
                        code: HttpStatusCode.BadRequest);
                    return;
                }
                var receipt = service.SteerLongTermJob(jobId, message);
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(receipt),
                    code: receipt.Accepted ? HttpStatusCode.Accepted : HttpStatusCode.Conflict);
            }, HttpMethod.Post, KliveAgentPerms.JobsManage);

            await CreateDurableRoute("/kliveagent/jobs/stop", async req =>
            {
                var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent);
                string jobId = body?.jobId;
                bool stopped = service.StopLongTermJob(jobId);
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = stopped }),
                    code: stopped ? HttpStatusCode.OK : HttpStatusCode.Conflict);
            }, HttpMethod.Post, KliveAgentPerms.JobsManage);

            await CreateDurableRoute("/kliveagent/jobs/resume", async req =>
            {
                var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent);
                string jobId = body?.jobId;
                bool resumed = await service.ResumeLongTermJobAsync(jobId);
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = resumed }),
                    code: resumed ? HttpStatusCode.OK : HttpStatusCode.Conflict);
            }, HttpMethod.Post, KliveAgentPerms.JobsManage);
        }

        private async Task RegisterNotificationRoutes()
        {
            await CreateDurableRoute("/kliveagent/notifications", async req =>
            {
                bool unreadOnly = string.Equals(
                    req.userParameters["unreadOnly"], "true", StringComparison.OrdinalIgnoreCase);
                int? limit = ParseOptionalLimit(req.userParameters["limit"]);
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(service.GetNotifications(unreadOnly, limit)));
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateDurableRoute("/kliveagent/notifications/read", async req =>
            {
                var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent);
                string notificationId = body?.notificationId;
                bool marked = await service.MarkNotificationReadAsync(notificationId);
                await req.ReturnResponse(
                    JsonConvert.SerializeObject(new { success = marked }),
                    code: marked ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);

            await CreateDurableRoute("/kliveagent/notifications/read-all", async req =>
            {
                int marked = await service.MarkAllNotificationsReadAsync();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { success = true, marked }));
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);
        }

        private async Task RegisterMemoryRoutes()
        {
            await CreateRoute("/kliveagent/memories", async (req) =>
            {
                try
                {
                    var query = req.userParameters["query"] ?? "";
                    var memories = string.IsNullOrEmpty(query)
                        ? await service.Memory.GetAllMemoriesAsync()
                        : await service.Memory.RecallMemoriesAsync(query);
                    await req.ReturnResponse(JsonConvert.SerializeObject(memories));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.MemoriesRead);

            await CreateRoute("/kliveagent/memories/add", async (req) =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<AgentMemoryEntry>(req.userMessageContent);
                    if (body == null || string.IsNullOrWhiteSpace(body.Content))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Content is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    var entry = await service.Memory.SaveMemoryAsync(
                        body.Content,
                        body.Tags?.ToArray(),
                        "user",
                        body.Importance);

                    await req.ReturnResponse(JsonConvert.SerializeObject(entry));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.MemoriesManage);

            await CreateRoute("/kliveagent/memories/delete", async (req) =>
            {
                try
                {
                    var body = JsonConvert.DeserializeObject<dynamic>(req.userMessageContent);
                    string id = body?.id;
                    if (string.IsNullOrEmpty(id))
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "id is required." }),
                            code: HttpStatusCode.BadRequest);
                        return;
                    }

                    var deleted = await service.Memory.DeleteMemoryAsync(id);
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { success = deleted }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.MemoriesManage);

            await CreateRoute("/kliveagent/shortcuts", async (req) =>
            {
                try
                {
                    var shortcuts = await service.Memory.GetShortcutsAsync();
                    await req.ReturnResponse(JsonConvert.SerializeObject(shortcuts));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);
        }

        // ── Stats ──

        /// <summary>The Service Surface: what the agent can do to the rest of the platform, and what it
        /// has actually done. The audit is a durable answer to "what did it just change".</summary>
        private async Task RegisterServiceToolRoutes()
        {
            // Durable: worth reading precisely when the agent is wedged or warming up.
            await CreateDurableRoute("/kliveagent/servicetools", async (req) =>
            {
                try
                {
                    var registry = service.ServiceTools?.Registry;
                    if (registry == null)
                    {
                        await req.ReturnResponse(JsonConvert.SerializeObject(new { ready = false, services = Array.Empty<object>() }));
                        return;
                    }

                    var payload = registry.Services.Select(s => new
                    {
                        key = s.Key,
                        displayName = s.DisplayName,
                        summary = s.Summary,
                        annotated = s.Annotated,
                        tools = s.Groups.Select(g => g.ToolName).ToList(),
                        operations = s.Operations.Select(o => new
                        {
                            op = o.Op,
                            tool = o.ToolName,
                            description = o.Description,
                            mutating = o.Mutating,
                            destructive = o.Destructive,
                            verified = o.Verified,
                        }).ToList(),
                    }).ToList();

                    await req.ReturnResponse(JsonConvert.SerializeObject(new
                    {
                        ready = true,
                        serviceCount = registry.Services.Count,
                        operationCount = registry.Operations.Count,
                        services = payload,
                    }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);

            await CreateDurableRoute("/kliveagent/servicetools/audit", async (req) =>
            {
                try
                {
                    int limit = int.TryParse(req.userParameters?.Get("limit"), out var parsed) ? Math.Clamp(parsed, 1, 500) : 100;
                    var entries = service.ServiceTools?.Audit.Recent(limit) ?? new List<OmniToolAuditEntry>();
                    await req.ReturnResponse(JsonConvert.SerializeObject(entries.Select(e => new
                    {
                        atUtc = e.AtUtc,
                        tool = e.Tool,
                        op = e.Op,
                        service = e.Service,
                        mutating = e.Mutating,
                        success = e.Success,
                        durationMs = e.DurationMs,
                        arguments = e.RedactedArguments,
                        error = e.Error,
                    })));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);
        }

        // ── v2: goal metrics, the engine per conversation, the goal suite ──

        private async Task RegisterV2Routes()
        {
            // What the switch from v1 is judged on: done rate, pushes, wall time, steps, cache rate, tool
            // failures, verifier refusals, asks. Klives's own goals by default; ?suite=<id> or all for suite runs.
            await CreateDurableRoute("/kliveagent/stats/goals", async req =>
            {
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live goal statistics");
                int days = int.TryParse(req.userParameters["days"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? Math.Clamp(parsed, 1, 365) : 30;
                string? suite = req.userParameters["suite"];
                var records = service.V2.Goals.Since(DateTime.UtcNow.AddDays(-days));
                records = string.IsNullOrWhiteSpace(suite) ? records.Where(r => r.Suite == null).ToList()
                    : suite == "all" ? records : records.Where(r => r.Suite == suite).ToList();
                await req.ReturnResponse(JsonConvert.SerializeObject(V2.V2GoalJournal.BuildStats(records, days)));
            }, HttpMethod.Get, KliveAgentPerms.StatusView);

            // Which engine one conversation runs on: v1, v2, or default (the KliveAgent_Engine setting).
            await CreateDurableRoute("/kliveagent/conversations/engine", async req =>
            {
                Newtonsoft.Json.Linq.JObject body;
                try { body = Newtonsoft.Json.Linq.JObject.Parse(string.IsNullOrWhiteSpace(req.userMessageContent) ? "{}" : req.userMessageContent); }
                catch (JsonException) { body = new Newtonsoft.Json.Linq.JObject(); }
                string? conversationId = (string?)body["conversationId"];
                string engine = ((string?)body["engine"] ?? "default").Trim().ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(conversationId) || engine is not ("v1" or "v2" or "default"))
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = "conversationId and engine (v1, v2 or default) are required." }),
                        code: HttpStatusCode.BadRequest);
                    return;
                }
                bool set = await service.SetConversationEngineAsync(conversationId, engine);
                await req.ReturnResponse(set
                        ? JsonConvert.SerializeObject(new { conversationId, engine = KliveAgent.NormalizeEngine(engine) ?? "default" })
                        : JsonConvert.SerializeObject(new { error = "Conversation not found." }),
                    code: set ? HttpStatusCode.OK : HttpStatusCode.NotFound);
            }, HttpMethod.Post, KliveAgentPerms.ChatUse);

            // The goal suite: body { engine: "v2" | "v1", goals?: ["text" | { text, expect }] }. Without goals it
            // runs the read-only goals from the 29 Nov audit. Returns at once; GET /kliveagent/evals follows it.
            await CreateDurableRoute("/kliveagent/evals/run", async req =>
            {
                Newtonsoft.Json.Linq.JObject body;
                try { body = Newtonsoft.Json.Linq.JObject.Parse(string.IsNullOrWhiteSpace(req.userMessageContent) ? "{}" : req.userMessageContent); }
                catch (JsonException) { body = new Newtonsoft.Json.Linq.JObject(); }
                string engine = KliveAgent.NormalizeEngine((string?)body["engine"]) ?? "v2";
                var goals = new List<V2.V2EvalGoal>();
                if (body["goals"] is Newtonsoft.Json.Linq.JArray list)
                    foreach (var item in list.Take(50))
                    {
                        if (item.Type == Newtonsoft.Json.Linq.JTokenType.String && item.ToString().Trim() is { Length: > 0 } text) goals.Add(new V2.V2EvalGoal(text));
                        else if (item is Newtonsoft.Json.Linq.JObject goal && ((string?)goal["text"])?.Trim() is { Length: > 0 } goalText)
                            goals.Add(new V2.V2EvalGoal(goalText, (string?)goal["expect"]));
                    }
                var run = service.V2.Evals.Start(engine, goals);
                await req.ReturnResponse(JsonConvert.SerializeObject(run.Summary()), code: HttpStatusCode.Accepted);
            }, HttpMethod.Post, KliveAgentPerms.CapabilitiesExecute);

            // Tags every memory that has none yet with what it is about (one small model call per 15 memories).
            // POST starts the pass (once at a time); GET says how far it is.
            await CreateDurableRoute("/kliveagent/memories/tag", async req =>
            {
                bool started = service.V2.Tagger.Start();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { started, status = service.V2.Tagger.Status() }),
                    code: started ? HttpStatusCode.Accepted : HttpStatusCode.OK);
            }, HttpMethod.Post, KliveAgentPerms.MemoriesManage);

            await CreateDurableRoute("/kliveagent/memories/tag", async req =>
            {
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live memory tagging progress");
                await req.ReturnResponse(JsonConvert.SerializeObject(service.V2.Tagger.Status()));
            }, HttpMethod.Get, KliveAgentPerms.MemoriesRead);

            await CreateDurableRoute("/kliveagent/evals/stop", async req =>
            {
                await req.ReturnResponse(JsonConvert.SerializeObject(new { stopping = service.V2.Evals.Stop() }));
            }, HttpMethod.Post, KliveAgentPerms.CapabilitiesExecute);

            // ?id=<suite> for one suite in full (every goal's reply), else the newest suites' summaries.
            await CreateDurableRoute("/kliveagent/evals", async req =>
            {
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live goal-suite results");
                string? id = req.userParameters["id"];
                if (!string.IsNullOrWhiteSpace(id))
                {
                    var run = service.V2.Evals.Get(id);
                    await req.ReturnResponse(run == null ? JsonConvert.SerializeObject(new { error = "No such suite." }) : JsonConvert.SerializeObject(new { summary = run.Summary(), run }),
                        code: run == null ? HttpStatusCode.NotFound : HttpStatusCode.OK);
                    return;
                }
                await req.ReturnResponse(JsonConvert.SerializeObject(service.V2.Evals.Recent().Select(r => r.Summary())));
            }, HttpMethod.Get, KliveAgentPerms.StatusView);
        }

        private async Task RegisterStatsRoutes()
        {
            await CreateDurableRoute("/kliveagent/stats/prompt-cache", async req =>
            {
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live prompt-cache statistics");
                try
                {
                    var result = service.PromptCache.GetSnapshot(req.userParameters["range"], req.userParameters["bucket"]);
                    await req.ReturnResponse(JsonConvert.SerializeObject(result,
                        new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() }));
                }
                catch (ArgumentException ex)
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(new { error = ex.Message }), code: HttpStatusCode.BadRequest);
                }
            }, HttpMethod.Get, KliveAgentPerms.StatusView);

            // Script health: failure classes, what the engine repaired, compile times. A durable route so
            // the page can show it while the model side is still warming up.
            await CreateDurableRoute("/kliveagent/stats/scripts", async req =>
            {
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live script statistics");
                int days = int.TryParse(req.userParameters["days"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 30;
                await req.ReturnResponse(JsonConvert.SerializeObject(service.Stats.BuildScriptHealth(days)));
            }, HttpMethod.Get, KliveAgentPerms.StatusView);

            // Tool speed: what each tool and operation really takes here, and the ranking per goal that the
            // [Tool speed] prompt block is built from. v2's tools are listed too ("v2:…"), and are not in the
            // ranking. Durations only, never arguments or results.
            await CreateDurableRoute("/kliveagent/stats/tools", async req =>
            {
                KliveAPI.Caching.CacheDeps.MarkUncacheable("live tool-speed statistics");
                var speed = service.ToolSpeed;
                await req.ReturnResponse(speed == null
                    ? JsonConvert.SerializeObject(new { ready = false })
                    : JsonConvert.SerializeObject(speed.BuildReport(service.V2ToolSpeed), new JsonSerializerSettings
                    {
                        ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver(),
                        Converters = { new Newtonsoft.Json.Converters.StringEnumConverter() },
                    }));
            }, HttpMethod.Get, KliveAgentPerms.StatusView);

            await CreateRoute("/kliveagent/stats/summary", async (req) =>
            {
                try
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(service.Stats.BuildFlatSummary()));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.StatusView);

            await CreateRoute("/kliveagent/stats", async (req) =>
            {
                try
                {
                    await req.ReturnResponse(JsonConvert.SerializeObject(service.Stats.GetSummary(),
                        new JsonSerializerSettings { ContractResolver = new Newtonsoft.Json.Serialization.CamelCasePropertyNamesContractResolver() }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Get, KliveAgentPerms.HistoryRead);
        }

        /// <summary>Responses that may carry revealed credentials or live run state are never cached.</summary>
        private static WebHeaderCollection NoStore() => new() { ["Cache-Control"] = "no-store" };

        internal static int? ParseOptionalLimit(string? value)
        {
            if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
            {
                return null;
            }

            return Math.Clamp(parsed, 1, 50);
        }


        /// <summary>Pure static readers for the KliveAgent chat bodies. Before this, the four chat
        /// handlers deserialised into dynamic and cast each field (body?.requestId, body?.approved),
        /// so a field of the wrong JSON type threw a Newtonsoft conversion error into the handler's
        /// catch-all and answered HTTP 500. These keep every success path identical: an ABSENT or
        /// JSON-null field leaves the caller's old default in place, a correctly typed field reads
        /// exactly as before, and anything else returns false with a message naming the field so the
        /// route answers 400.</summary>
        public static class KliveAgentBody
        {
            internal static bool TryReadString(Newtonsoft.Json.Linq.JObject? body, string field, out string? value, out string? error)
            {
                value = null;
                error = null;
                if (body == null) return true;
                Newtonsoft.Json.Linq.JToken? token = body[field];
                if (token == null || token.Type == Newtonsoft.Json.Linq.JTokenType.Null) return true;
                if (token.Type != Newtonsoft.Json.Linq.JTokenType.String)
                {
                    error = "Field '" + field + "' must be a string.";
                    return false;
                }
                value = (string?)token;
                return true;
            }

            internal static bool TryReadBool(Newtonsoft.Json.Linq.JObject? body, string field, out bool value, out string? error)
            {
                value = false;
                error = null;
                if (body == null) return true;
                Newtonsoft.Json.Linq.JToken? token = body[field];
                if (token == null || token.Type == Newtonsoft.Json.Linq.JTokenType.Null) return true;
                if (token.Type != Newtonsoft.Json.Linq.JTokenType.Boolean)
                {
                    error = "Field '" + field + "' must be true or false.";
                    return false;
                }
                value = (bool)token;
                return true;
            }

            internal static Newtonsoft.Json.Linq.JObject? TryParseBody(string? raw, out string? error)
            {
                error = null;
                if (string.IsNullOrWhiteSpace(raw)) return null;
                try
                {
                    Newtonsoft.Json.Linq.JToken token = Newtonsoft.Json.Linq.JToken.Parse(raw);
                    if (token.Type == Newtonsoft.Json.Linq.JTokenType.Object) return (Newtonsoft.Json.Linq.JObject)token;
                }
                catch { }
                error = "The request body must be a JSON object.";
                return null;
            }
        }

        // Outcome of the last /kliveagent/reindex, shown on /kliveagent/status as "reindex" (null until one runs).
        private volatile object? lastReindex;

        private async Task RegisterIndexRoutes()
        {
            // POST /kliveagent/reindex — trigger a full codebase index rebuild
            await CreateRoute("/kliveagent/reindex", async (req) =>
            {
                try
                {
                    if (service.CodebaseIndex == null)
                    {
                        await req.ReturnResponse(
                            JsonConvert.SerializeObject(new { error = "Codebase index not initialized." }),
                            code: HttpStatusCode.ServiceUnavailable);
                        return;
                    }

                    var startedUtc = DateTime.UtcNow;
                    lastReindex = new { state = "running", startedUtc, finishedUtc = (DateTime?)null, error = (string?)null };
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await service.CodebaseIndex.RebuildAsync();
                            if (service.SymbolGraph != null)
                                await service.SymbolGraph.BuildAsync();
                            service.RepoMap?.InvalidateCache();
                            lastReindex = new { state = "succeeded", startedUtc, finishedUtc = (DateTime?)DateTime.UtcNow, error = (string?)null };
                        }
                        catch (Exception ex)
                        {
                            lastReindex = new { state = "failed", startedUtc, finishedUtc = (DateTime?)DateTime.UtcNow, error = (string?)ex.Message };
                            await service.ServiceLogError(ex, "[KliveAgent] Codebase reindex failed.");
                        }
                    });

                    await req.ReturnResponse(JsonConvert.SerializeObject(
                        new { status = "Rebuild started in background." }));
                }
                catch (Exception ex)
                {
                    await req.ReturnResponse(
                        JsonConvert.SerializeObject(new ErrorInformation(ex)),
                        code: HttpStatusCode.InternalServerError);
                }
            }, HttpMethod.Post, KliveAgentPerms.IndexRebuild);
        }
    }
}

