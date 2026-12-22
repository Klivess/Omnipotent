using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using System.Net;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Web;
using System.Collections.Specialized;
using Omnipotent.Profiles;
using System.Management.Automation.Runspaces;
using static Omnipotent.Profiles.KMProfileManager;
using System.Security.Cryptography.X509Certificates;
using System.Management.Automation;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using Microsoft.VisualBasic.FileIO;
using DSharpPlus.Entities;
using Org.BouncyCastle.Asn1.IsisMtt.Ocsp;
using Org.BouncyCastle.Asn1.Ocsp;
using Org.BouncyCastle.Crypto;
using Microsoft.PowerShell.Commands;
using System.Security.Cryptography;
using OmniDefenceService = Omnipotent.Services.OmniDefence.OmniDefence;
using Omnipotent.Services.OmniDefence;
using Omnipotent.Services.OmniDefence.Fingerprint;
using Omnipotent.Services.KliveAPI.Caching;
using Omnipotent.Services.KliveAPI.Telemetry;
using Omnipotent.Profiles.Permissions;


namespace Omnipotent.Services.KliveAPI
{
    public class KliveAPI : OmniService
    {
        // Served verbatim from GET / — a friendly landing page for humans and the
        // countless scraper/attack bots that ping the API root.
        private const string RootLandingText = """




                                             ............ ....
                             :::.:    .......:-*#%%%%%%%#=+%%*::..
                             .:-*+====++**######**%@@@@@@@@@@@@#-..
                               ..:-*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#:.
                        .:=--::::::-*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@%:.
                        ..:*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-.
                           .:-*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-..:.
                          .:::--=%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@*-:.
                          .::-=*%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@*:.
                   ..----=+%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@+:.
                    ...:-=+#%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@=..
                   ..-*##%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#%@=.
                     ..:::-==%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-+%-.
                       .::=%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-:*:.
                     ...:+#@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#+=:-..
                    .:#@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@:::..
                     ....::=*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#%-.
                      ..-*%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#%+-.
                      .:=----:::%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-==:.
                           ..:+@@@%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@+#@:.:..
                          .:-+=-:=%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@%:*#..
                           ...:.--:#@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@=:*-.
                                 .:-@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-:=..
                                   .-@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@:...
                                ..:---#@@@@@@@@@@@@@@@@@@@@@@@@@@@@#..
                               .:%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@=.
                              ..#@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@+:.
                              .-@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#:.
                             .:%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@+:..
                             .-@@@@@@@@@@@@@@@@@@@@@@@@@@@@#-:.
                             .-@@@@@@@@@@@@@@@@@@@@@@@@@@@@%-..
                             .:%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@=:.
                             ::=%@@@@@@@@@@@@@@@@@@@@@@@@@@@%=:.
                          ..:*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#..
                         .:*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@%..
                        .:%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@::
                       .:%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-.
                      .:%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@%-.
                      :*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#:.
                     .=@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@+..
                    .:@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@:.
                   ..*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@*..
                   ..*@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@-.
                    ..+@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@=.
                      .:-*%@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@#-..
                         ..::-==++++++++++++**#####%%%##*==-::.:.
                                             ...........




                                                                                                    Hey there, either youre a human or one of the thousands of scraper/cyberattack bots pinging my API. Anyway, you should check out my github! https://github.com/Klivess
                """;

        public static int apiPORT = 443;
        public static int apiHTTPPORT = 5000;
        public static string domainName = "klive.dev"; //This is the domain name that the SSL certificate will be signed for. It should be the same as the domain name that the API will be accessed from.
        public HttpListener listener = new HttpListener();
        private bool ContinueListenLoop = true;
        private Task<HttpListenerContext> getContextTask;

        public enum RequestBodyMode
        {
            Buffered = 0,
            Streaming = 1
        }

        public struct RouteInfo
        {
            public Func<UserRequest, Task> action;
            /// <summary>The permission that gates this route (Public / SignedIn pseudo-keys included).</summary>
            public PermissionDef permission;
            public HttpMethod method;
            public string normalizedMethod;
            public RequestBodyMode requestBodyMode;
            public long? maxBodyBytes;
        }
        public struct WebSocketRouteInfo
        {
            public Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfileManager.KMProfile?, Task> handler;
            public PermissionDef permission;
            /// <summary>On a Public route: what a caller who came in with a profile must keep holding.</summary>
            public PermissionDef? profilePermission;
            public bool agentAuth;
        }

        // Largest clock buckets a cached answer may use while one of the caller's grants (or a
        // suspension) is due to lapse. A bucket no longer than the time left ends the entry by then.
        private static readonly TimeSpan[] AccessExpiryBuckets =
        {
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5),
            TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(6), TimeSpan.FromDays(1),
        };

        /// <summary>
        /// A grant that lapses on the clock moves no version, so a cached answer built with it (decrypted
        /// passwords behind accounts.secrets.reveal, say) used to be replayed after it had expired. The
        /// fill now also depends on a clock bucket that ends no later than the profile's next lapse.
        /// </summary>
        internal static void NoteAccessExpiry(KMProfileManager.KMProfile profile, DateTime nowUtc)
        {
            try
            {
                if (profile == null || profile.IsOwner) return;
                DateTime? next = profile.SuspendedUntilUtc is DateTime until && until > nowUtc ? until : null;
                foreach (var grant in profile.Grants ?? new List<PermissionGrant>())
                {
                    if (grant?.ExpiresUtc is DateTime expires && expires > nowUtc && (next == null || expires < next))
                        next = expires;
                }
                if (next == null) return;
                TimeSpan left = next.Value - nowUtc;
                TimeSpan bucket = AccessExpiryBuckets.LastOrDefault(b => b <= left);
                if (bucket == TimeSpan.Zero) CacheDeps.MarkUncacheable("access grant about to lapse");
                else CacheDeps.NoteTimeBucket(bucket);
            }
            catch
            {
                CacheDeps.MarkUncacheable("access expiry unknown");
            }
        }

        /// <summary>A registered route as the permission catalog shows it.</summary>
        public sealed record RouteDescriptor(string Path, string Method, string Kind, PermissionDef Permission);

        /// <summary>Every registered HTTP and WebSocket route with the permission that gates it.</summary>
        public IReadOnlyList<RouteDescriptor> DescribeRoutes()
        {
            var list = new List<RouteDescriptor>();
            foreach (var (path, info) in ControllerLookup)
                list.Add(new RouteDescriptor(path, info.normalizedMethod, info.requestBodyMode == RequestBodyMode.Streaming ? "streaming" : "route", info.permission));
            foreach (var (key, info) in AdditionalMethodRoutes)
                list.Add(new RouteDescriptor(PathOfMethodRouteKey(key), info.normalizedMethod, info.requestBodyMode == RequestBodyMode.Streaming ? "streaming" : "route", info.permission));
            foreach (var (path, info) in WebSocketRouteLookup)
                list.Add(new RouteDescriptor(path, "WS", "websocket", info.permission));
            return list.OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Receives a route handler's response instead of the real HttpListener
        /// response when a UserRequest runs as a /batch sub-request.
        /// </summary>
        public sealed class CapturedResponse
        {
            public int StatusCode = 200;
            public string ContentType = "application/json";
            public NameValueCollection Headers = new();
            public byte[] Body = Array.Empty<byte>();
            public bool Completed;
            // Which response helper produced this, so a batch fill stored in the shared
            // cache carries the same binary/text semantics a direct GET would.
            public bool IsBinary;
        }

        /// <summary>
        /// Mutable request-body telemetry shared by every copy of a UserRequest.
        /// Streaming handlers can report a length/hash explicitly; otherwise the
        /// streaming wrapper reports them automatically when the body is consumed.
        /// </summary>
        public sealed class RequestBodyAuditState
        {
            private readonly object sync = new();
            private long bodyLength;
            private string? bodySha256;
            private bool explicitlyReported;
            private bool oversized;

            internal RequestBodyAuditState(long defaultBodyLength)
            {
                bodyLength = Math.Max(0, defaultBodyLength);
            }

            public long BodyLength
            {
                get { lock (sync) return bodyLength; }
            }

            public string? BodySha256
            {
                get { lock (sync) return bodySha256; }
            }

            /// <summary>
            /// Overrides the automatically observed body telemetry. This is useful
            /// when a handler delegates consumption to another component.
            /// </summary>
            public void Report(long length, string? sha256)
            {
                if (length < 0) throw new ArgumentOutOfRangeException(nameof(length));
                lock (sync)
                {
                    if (oversized) return;
                    bodyLength = length;
                    bodySha256 = string.IsNullOrWhiteSpace(sha256)
                        ? null
                        : sha256.Trim().ToUpperInvariant();
                    explicitlyReported = true;
                }
            }

            internal void ReportAutomatically(long length, string? sha256)
            {
                lock (sync)
                {
                    if (explicitlyReported || oversized) return;
                    bodyLength = Math.Max(0, length);
                    bodySha256 = string.IsNullOrWhiteSpace(sha256) ? null : sha256;
                }
            }

            internal void ReportOversized(long minimumObservedLength)
            {
                lock (sync)
                {
                    oversized = true;
                    bodyLength = Math.Max(bodyLength, minimumObservedLength);
                    bodySha256 = null;
                    // A later limit violation is authoritative and cannot be hidden by
                    // telemetry a handler reported before it attempted the next read.
                    explicitlyReported = false;
                }
            }
        }

        public struct UserRequest
        {
            public string route;
            public HttpListenerContext context;
            public HttpListenerRequest req;
            public NameValueCollection userParameters;
            public KMProfileManager.KMProfile? user;
            /// <summary>The signed-in session behind <see cref="user"/> (null for password/API credentials).</summary>
            [JsonIgnore]
            public Omnipotent.Profiles.Sessions.KMSession? session;
            /// <summary>The permission that gated this route.</summary>
            [JsonIgnore]
            public PermissionDef? permission;
            public string userMessageContent;

            /// <summary>
            /// In-handler permission refinement ("may this caller also see X?"). Registers the caller's
            /// access as a cache dependency, so a response that depended on it is never replayed after
            /// their access changes.
            /// </summary>
            public bool Can(PermissionDef permission)
            {
                if (user != null)
                {
                    CacheDeps.NoteRead(KMProfileManager.AccessDependencyKey(user.UserID));
                    NoteAccessExpiry(user, DateTime.UtcNow);
                }
                return AccessEvaluator.Can(user, permission);
            }
            public byte[] userMessageBytes;

            // NOTE: UserRequest is a struct that gets copied around — any state that
            // must survive copies has to be a reference type (copies share the ref).
            [JsonIgnore]
            internal Stopwatch? requestTimer;
            [JsonIgnore]
            internal CapturedResponse? capture;
            // Tee target for the response cache: set during a cache-miss fill so
            // ReturnResponse/ReturnBinaryResponse additionally record what they emit,
            // without diverting the real socket write. Reference type, shared across
            // struct copies just like capture/requestTimer.
            [JsonIgnore]
            internal Caching.ResponseRecording? recording;
            [JsonIgnore]
            internal Stream? streamingRequestBody;
            // Per-request stage timing (reference type: shared across struct copies).
            [JsonIgnore]
            internal RequestTrace? trace;

            /// <summary>
            /// The request's telemetry trace. Handlers may add named spans, e.g.
            /// <c>using (req.Trace?.Span("db")) { ... }</c>.
            /// </summary>
            [JsonIgnore]
            public RequestTrace? Trace => trace;
            [JsonIgnore]
            internal RequestBodyAuditState? requestBodyAudit;

            /// <summary>
            /// The unread, bounded request body for a streaming route. Buffered
            /// routes continue to use userMessageBytes/userMessageContent.
            /// </summary>
            [JsonIgnore]
            public Stream RequestBodyStream => streamingRequestBody ?? Stream.Null;

            /// <summary>
            /// Shared request-body telemetry used by the OmniDefence request audit.
            /// </summary>
            [JsonIgnore]
            public RequestBodyAuditState? RequestBodyAudit => requestBodyAudit;

            public void ReportRequestBodyAudit(long bodyLength, string? sha256)
            {
                if (requestBodyAudit == null)
                {
                    throw new InvalidOperationException("Request body audit state is only available on streaming routes.");
                }
                requestBodyAudit.Report(bodyLength, sha256);
            }

            [JsonIgnore]
            public KliveAPI ParentService;
            public async Task ReturnResponse(string response, string contentType = "application/json", NameValueCollection headers = null, HttpStatusCode code = HttpStatusCode.OK)
            {
                trace?.Enter(TelemetryStage.Encode);
                try
                {
                    if (contentType == "application/json")
                    {
                        if (OmniPaths.IsValidJson(response) != true)
                        {
                            response = JsonConvert.SerializeObject(response);
                        }
                    }

                    // Batch sub-request: divert everything into the capture buffer,
                    // leave the real HttpListener response untouched.
                    if (capture != null)
                    {
                        capture.StatusCode = (int)code;
                        capture.ContentType = contentType;
                        if (headers != null) capture.Headers.Add(headers);
                        capture.Body = Encoding.UTF8.GetBytes(response);
                        capture.Completed = true;
                        capture.IsBinary = false;
                        if (trace != null)
                        {
                            trace.ResponseRawBytes = trace.ResponseBytes = capture.Body.Length;
                            trace.Enter(TelemetryStage.Teardown);
                        }
                        return;
                    }

                    HttpListenerResponse resp = context.Response;
                    resp.Headers.Set("Content-Type", contentType);
                    if (headers != null)
                    {
                        for (global::System.Int32 i = 0; i < headers.Count; i++)
                        {
                            resp.Headers.Add(headers.GetKey(i), headers.Get(i));
                        }
                    }
                    if (req.HttpMethod == "OPTIONS")
                    {
                        // Name the headers rather than answering "*". A wildcard never covers
                        // Authorization, so a browser cannot reuse a cached preflight for any request
                        // that carries it, and every request from the website does: each one was
                        // costing two round trips (preflights were 44% of all requests served).
                        resp.Headers.Set("Access-Control-Allow-Headers", PreflightAllowedHeaders(req.Headers["Access-Control-Request-Headers"]));
                        resp.Headers.Set("Access-Control-Allow-Methods", "*");
                        resp.Headers.Set("Access-Control-Max-Age", "1728000");
                        resp.Headers.Set("Vary", "Access-Control-Request-Headers");
                    }
                    resp.Headers.Set("Access-Control-Allow-Origin", "*");
                    resp.Headers.Set("Access-Control-Expose-Headers", "*");

                    bool confidentialResponse = IsSensitiveSettingsRoute(route);
                    if (confidentialResponse) ApplySensitiveSettingsResponseHeaders(resp.Headers);

                    byte[] buffer = Encoding.UTF8.GetBytes(response);
                    if (trace != null) trace.ResponseRawBytes = buffer.Length;

                    // Cache tee: record the uncompressed response before the ETag/304
                    // and compression branches run, so a fill that answers 304 to its
                    // own client still stores the full body. buffer is a fresh array
                    // that is never mutated below (compression reassigns the local), so
                    // the recording can hold the reference without copying.
                    recording?.Record((int)code, contentType, headers, buffer, isBinary: false);

                    // ETag / If-None-Match => 304 for successful GETs. Weak tag over the
                    // uncompressed bytes (one tag covers every Content-Encoding), checked
                    // before compression so matches cost no compression CPU.
                    const int MaxETagPayloadBytes = 8 * 1024 * 1024;
                    if (req.HttpMethod == "GET" && code == HttpStatusCode.OK
                        && !HttpResponseHelpers.HasNoStore(resp.Headers["Cache-Control"])
                        && buffer.Length > 0 && buffer.Length <= MaxETagPayloadBytes)
                    {
                        trace?.Enter(TelemetryStage.ETag);
                        string etag = HttpResponseHelpers.ComputeWeakETag(buffer);
                        resp.Headers.Set("ETag", etag);
                        resp.Headers.Set("Cache-Control", "private, no-cache");
                        if (HttpResponseHelpers.ETagMatches(req.Headers["If-None-Match"], etag))
                        {
                            SetTimingHeaders(resp);
                            resp.StatusCode = (int)HttpStatusCode.NotModified;
                            resp.ContentLength64 = 0;
                            trace?.Enter(TelemetryStage.ResponseWrite);
                            if (trace != null) { trace.NotModified = true; trace.ResponseBytes = 0; }
                            resp.OutputStream.Close();
                            trace?.Enter(TelemetryStage.Teardown);
                            return;
                        }
                    }

                    if (req.HttpMethod == "HEAD")
                    {
                        // A HEAD response carries headers only. Writing the body into it threw, and the
                        // error path turned every HEAD (even "HEAD /") into a 500.
                        SetTimingHeaders(resp);
                        resp.StatusCode = (int)code;
                        resp.ContentLength64 = 0;
                        trace?.Enter(TelemetryStage.ResponseWrite);
                        if (trace != null) trace.ResponseBytes = 0;
                        resp.OutputStream.Close();
                        trace?.Enter(TelemetryStage.Teardown);
                        return;
                    }

                    // Negotiated compression for compressible payloads worth the CPU.
                    if (!confidentialResponse && HttpResponseHelpers.IsCompressibleContentType(contentType))
                    {
                        resp.Headers.Set("Vary", "Accept-Encoding");
                        if (buffer.Length >= 1024 && string.IsNullOrEmpty(resp.Headers["Content-Encoding"]))
                        {
                            var encoding = HttpResponseHelpers.PickEncoding(req.Headers["Accept-Encoding"]);
                            if (encoding != HttpResponseHelpers.ContentEncoding.None)
                            {
                                trace?.Enter(TelemetryStage.Compress);
                                byte[] compressed = HttpResponseHelpers.Compress(buffer, encoding);
                                if (compressed.Length < buffer.Length)
                                {
                                    buffer = compressed;
                                    resp.Headers.Set("Content-Encoding", HttpResponseHelpers.EncodingHeaderValue(encoding));
                                    recording?.RecordCompressedVariant(encoding, compressed);
                                    if (trace != null) trace.Encoding = HttpResponseHelpers.EncodingHeaderValue(encoding);
                                }
                            }
                        }
                    }

                    SetTimingHeaders(resp);
                    resp.ContentLength64 = buffer.Length;
                    resp.StatusCode = (int)code;
                    trace?.Enter(TelemetryStage.ResponseWrite);
                    if (trace != null) trace.ResponseBytes = buffer.Length;
                    using (Stream ros = resp.OutputStream)
                    {
                        await ros.WriteAsync(buffer, 0, buffer.Length);
                    }
                    trace?.Enter(TelemetryStage.Teardown);
                }
                catch (Exception ex)
                {
                    // A client that hung up mid-response surfaces as HttpListenerException
                    // ("nonexistent network connection"), IOException, or a disposed/socket
                    // error. That's the caller's doing, not a server fault: the connection
                    // is already gone, so log it quietly (no stack-trace spam) and don't
                    // attempt the doomed 500 write. Keeping it distinct stops benign
                    // disconnects from masking real errors in the log.
                    bool clientGone = ex is HttpListenerException
                        || ex is System.IO.IOException
                        || ex is ObjectDisposedException
                        || ex is System.Net.Sockets.SocketException;

                    if (clientGone)
                    {
                        if (trace != null) trace.ClientDisconnected = true;
                        _ = ParentService.ServiceLog($"Client disconnected before response completed for route: " +
                            (IsSensitiveSettingsRoute(route) ? $"{route} ({ex.GetType().Name})" : $"{UrlForLog(context.Request)} ({ex.GetType().Name}: {ex.Message})"));
                        if (capture != null)
                        {
                            capture.StatusCode = (int)HttpStatusCode.InternalServerError;
                            capture.Body = Encoding.UTF8.GetBytes("Client disconnected.");
                            capture.Completed = true;
                        }
                        return;
                    }

                    if (IsSensitiveSettingsRoute(route))
                        _ = ParentService.ServiceLogError($"Error while returning response for route: {route} ({ex.GetType().Name})");
                    else
                        _ = ParentService.ServiceLogError(ex, "Error while returning response for route: " + UrlForLog(context.Request));
                    if (capture != null)
                    {
                        capture.StatusCode = (int)HttpStatusCode.InternalServerError;
                        capture.ContentType = "text/plain";
                        capture.Body = Encoding.UTF8.GetBytes("Error occurred on server.");
                        capture.Completed = true;
                        return;
                    }
                    try
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                        context.Response.ContentType = "text/plain";
                        byte[] errorBytes = Encoding.UTF8.GetBytes("Error occurred on server.");
                        context.Response.ContentLength64 = errorBytes.Length;
                        await context.Response.OutputStream.WriteAsync(errorBytes);
                        context.Response.Close();
                    }
                    catch
                    {
                        // Response stream already closed, nothing more we can do
                    }
                }
            }

            public async Task ReturnBinaryResponse(byte[] data, string contentType, HttpStatusCode code = HttpStatusCode.OK, NameValueCollection headers = null)
            {
                trace?.Enter(TelemetryStage.Encode);
                try
                {
                    if (capture != null)
                    {
                        capture.StatusCode = (int)code;
                        capture.ContentType = contentType;
                        if (headers != null) capture.Headers.Add(headers);
                        capture.Body = data;
                        capture.Completed = true;
                        capture.IsBinary = true;
                        if (trace != null)
                        {
                            trace.ResponseRawBytes = trace.ResponseBytes = data?.Length ?? 0;
                            trace.Enter(TelemetryStage.Teardown);
                        }
                        return;
                    }

                    HttpListenerResponse resp = context.Response;
                    resp.ContentType = contentType;
                    resp.StatusCode = (int)code;
                    if (headers != null)
                    {
                        for (int i = 0; i < headers.Count; i++)
                        {
                            resp.Headers.Add(headers.GetKey(i), headers.Get(i));
                        }
                    }
                    resp.Headers.Set("Access-Control-Allow-Origin", "*");
                    resp.Headers.Set("Access-Control-Expose-Headers", "*");

                    bool confidentialResponse = IsSensitiveSettingsRoute(route);
                    if (confidentialResponse) ApplySensitiveSettingsResponseHeaders(resp.Headers);

                    byte[] buffer = data;
                    if (trace != null) trace.ResponseRawBytes = buffer?.Length ?? 0;

                    // Cache tee: binary bodies are caller-owned, so defensively copy.
                    recording?.Record((int)code, contentType, headers, (byte[])(data ?? Array.Empty<byte>()).Clone(), isBinary: true);

                    if (req.HttpMethod == "HEAD")
                    {
                        // Headers only, as in ReturnResponse: writing the body into a HEAD response throws.
                        SetTimingHeaders(resp);
                        resp.ContentLength64 = 0;
                        trace?.Enter(TelemetryStage.ResponseWrite);
                        if (trace != null) trace.ResponseBytes = 0;
                        resp.OutputStream.Close();
                        trace?.Enter(TelemetryStage.Teardown);
                        return;
                    }

                    // Same negotiated compression as ReturnResponse; the content-type
                    // allowlist naturally skips already-compressed media/archives.
                    if (!confidentialResponse && HttpResponseHelpers.IsCompressibleContentType(contentType))
                    {
                        resp.Headers.Set("Vary", "Accept-Encoding");
                        if (buffer.Length >= 1024 && string.IsNullOrEmpty(resp.Headers["Content-Encoding"]))
                        {
                            var encoding = HttpResponseHelpers.PickEncoding(req.Headers["Accept-Encoding"]);
                            if (encoding != HttpResponseHelpers.ContentEncoding.None)
                            {
                                trace?.Enter(TelemetryStage.Compress);
                                byte[] compressed = HttpResponseHelpers.Compress(buffer, encoding);
                                if (compressed.Length < buffer.Length)
                                {
                                    buffer = compressed;
                                    resp.Headers.Set("Content-Encoding", HttpResponseHelpers.EncodingHeaderValue(encoding));
                                    recording?.RecordCompressedVariant(encoding, compressed);
                                    if (trace != null) trace.Encoding = HttpResponseHelpers.EncodingHeaderValue(encoding);
                                }
                            }
                        }
                    }

                    SetTimingHeaders(resp);
                    resp.ContentLength64 = buffer.Length;
                    trace?.Enter(TelemetryStage.ResponseWrite);
                    if (trace != null) trace.ResponseBytes = buffer.Length;
                    using (Stream ros = resp.OutputStream)
                    {
                        await ros.WriteAsync(buffer, 0, buffer.Length);
                    }
                    trace?.Enter(TelemetryStage.Teardown);
                }
                catch (Exception ex)
                {
                    if (trace != null && (ex is HttpListenerException || ex is IOException || ex is ObjectDisposedException))
                    {
                        trace.ClientDisconnected = true;
                    }
                    if (IsSensitiveSettingsRoute(route))
                        _ = ParentService.ServiceLogError($"Error while returning binary response for route: {route} ({ex.GetType().Name})");
                    else
                        _ = ParentService.ServiceLogError(ex, "Error while returning binary response for route: " + UrlForLog(context.Request));
                }
            }

            /// <summary>
            /// Answers with a payload identified by <paramref name="etag"/>, a validator the caller
            /// derives cheaply (a file's size and write time, a render's inputs). A request that already
            /// holds that version gets a body-less 304 and <paramref name="load"/> never runs.
            /// <paramref name="cacheControl"/> decides how long the browser may reuse it without asking:
            /// image routes used to send neither, so every page view downloaded every picture again.
            /// </summary>
            public async Task ReturnValidatedBinaryResponse(string etag, Func<Task<byte[]>> load, string contentType,
                string cacheControl, NameValueCollection? headers = null)
            {
                if (capture == null && req.HttpMethod == "GET" && HttpResponseHelpers.ETagMatches(req.Headers["If-None-Match"], etag))
                {
                    trace?.Enter(TelemetryStage.Encode);
                    try
                    {
                        HttpListenerResponse resp = context.Response;
                        if (headers != null)
                        {
                            for (int i = 0; i < headers.Count; i++) resp.Headers.Set(headers.GetKey(i), headers.Get(i));
                        }
                        resp.Headers.Set("ETag", etag);
                        resp.Headers.Set("Cache-Control", cacheControl);
                        resp.Headers.Set("Access-Control-Allow-Origin", "*");
                        resp.Headers.Set("Access-Control-Expose-Headers", "*");
                        SetTimingHeaders(resp);
                        resp.StatusCode = (int)HttpStatusCode.NotModified;
                        resp.ContentLength64 = 0;
                        trace?.Enter(TelemetryStage.ResponseWrite);
                        if (trace != null) { trace.NotModified = true; trace.ResponseBytes = 0; }
                        resp.OutputStream.Close();
                        trace?.Enter(TelemetryStage.Teardown);
                    }
                    catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
                    {
                        if (trace != null) trace.ClientDisconnected = true;
                    }
                    return;
                }

                var merged = headers == null ? new NameValueCollection() : new NameValueCollection(headers);
                merged["ETag"] = etag;
                merged["Cache-Control"] = cacheControl;
                // A HEAD carries no body, so the payload (a whole file, a render) is never built for it.
                byte[] payload = capture == null && req.HttpMethod == "HEAD" ? Array.Empty<byte>() : await load();
                await ReturnBinaryResponse(payload, contentType, HttpStatusCode.OK, merged);
            }

            /// <summary>
            /// Serves a file with a validator built from its size and last write time (no hashing), so
            /// an unchanged file costs a 304. See <see cref="ReturnValidatedBinaryResponse"/>.
            /// </summary>
            public Task ReturnFileResponse(string path, string contentType, string cacheControl, NameValueCollection? headers = null)
            {
                var info = new FileInfo(path);
                string etag = "W/\"" + info.Length.ToString("x") + "-" + info.LastWriteTimeUtc.Ticks.ToString("x") + "\"";
                return ReturnValidatedBinaryResponse(etag, () => File.ReadAllBytesAsync(path), contentType, cacheControl, headers);
            }

            public Stream PrepareStreamResponse(string contentType, long contentLength, HttpStatusCode code = HttpStatusCode.OK, NameValueCollection headers = null)
            {
                if (capture != null)
                {
                    throw new NotSupportedException("Streaming routes cannot run inside /batch.");
                }
                // A streaming response can't be captured for the cache; mark the fill
                // so it is never stored (the socket write below proceeds normally).
                recording?.MarkStreaming();
                HttpListenerResponse resp = context.Response;
                resp.ContentType = contentType;
                resp.StatusCode = (int)code;
                // A negative length means the body's size isn't known until it has been written
                // (an archive built while it streams), so it goes out chunked.
                if (contentLength >= 0) resp.ContentLength64 = contentLength;
                else resp.SendChunked = true;
                if (headers != null)
                {
                    for (int i = 0; i < headers.Count; i++)
                    {
                        resp.Headers.Add(headers.GetKey(i), headers.Get(i));
                    }
                }
                resp.Headers.Set("Access-Control-Allow-Origin", "*");
                resp.Headers.Set("Access-Control-Expose-Headers", "*");
                if (IsSensitiveSettingsRoute(route)) ApplySensitiveSettingsResponseHeaders(resp.Headers);
                SetTimingHeaders(resp);
                if (trace != null)
                {
                    trace.ResponseRawBytes = trace.ResponseBytes = Math.Max(0, contentLength);
                    // Everything after this point is the handler streaming the body.
                    trace.Enter(TelemetryStage.ResponseWrite);
                }
                return resp.OutputStream;
            }

            /// <summary>
            /// Server-Timing lets browser devtools show real server processing time
            /// on every response; Timing-Allow-Origin is required for the website's
            /// cross-origin requests to read it.
            /// </summary>
            private void SetTimingHeaders(HttpListenerResponse resp)
            {
                try
                {
                    if (trace != null)
                    {
                        resp.Headers.Set("Server-Timing", trace.BuildServerTimingHeader());
                        resp.Headers.Set("X-KliveAPI-Trace", trace.TraceIdHex);
                    }
                    else
                    {
                        double ms = requestTimer?.Elapsed.TotalMilliseconds ?? 0;
                        resp.Headers.Set("Server-Timing", $"app;dur={ms.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)}");
                    }
                    resp.Headers.Set("Timing-Allow-Origin", "*");
                }
                catch
                {
                    // Never let observability headers break a response.
                }
            }
        }

        //Controller Lookup
        //Key: Route (example: /omniscience/getmessagecount)
        //Value: EventHandler<route, routeInfo>
        public ConcurrentDictionary<string, RouteInfo> ControllerLookup;
        /// <summary>
        /// Handlers for further HTTP methods on a path ControllerLookup already holds, keyed
        /// "METHOD /path". ControllerLookup keeps the first registration per path, which is what
        /// the route catalog, telemetry and batch read; dispatch looks here when a request's method
        /// is not the first one's, so GET /x and POST /x each reach their own handler.
        /// </summary>
        public ConcurrentDictionary<string, RouteInfo> AdditionalMethodRoutes;
        public ConcurrentDictionary<string, WebSocketRouteInfo> WebSocketRouteLookup;

        /// <summary>Headers the website sends, for a preflight that does not say which it wants.</summary>
        internal const string DefaultPreflightHeaders = "Authorization, Content-Type, X-Klive-Client, X-Klive-Page, Cache-Control, If-None-Match, Range";

        /// <summary>
        /// The Access-Control-Allow-Headers value for a preflight: the header names the browser asked
        /// for, echoed back. Anything that is not a plain list of header names falls back to the
        /// headers the website is known to send.
        /// </summary>
        public static string PreflightAllowedHeaders(string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested) || requested.Length > 1024) return DefaultPreflightHeaders;
            var names = new List<string>();
            foreach (string part in requested.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                // RFC 9110 token characters only: nothing here can break out of the header.
                if (part.Length > 64 || !part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return DefaultPreflightHeaders;
                names.Add(part);
            }
            return names.Count == 0 ? DefaultPreflightHeaders : string.Join(", ", names);
        }

        private KMProfileManager profileManager;
        private KliveApiStatisticsStore? apiStatistics;
        /// <summary>Requests recorded since statistics began (the lifetime total /KliveAPI/Statistics reports).</summary>
        public long TotalRequestsRecorded => apiStatistics?.TotalRequests ?? 0;
        /// <summary>Requests answered with a 5xx since statistics began.</summary>
        public long ServerErrorsRecorded => apiStatistics?.ServerErrorRequests ?? 0;

        // ── Request telemetry (per-stage tracing, histograms, materialized views) ──
        private readonly TelemetryOptions telemetryOptions = new();
        private ApiTelemetry? telemetry;
        private RuntimeSampler? runtimeSampler;
        private long _acceptsTotal;
        internal ApiTelemetry? Telemetry => telemetry;

        // ── Transparent response cache (dependency-versioned, never stale) ──
        private readonly ResponseCache responseCache = new();
        private volatile bool cacheEnabled;
        private volatile string[] cacheDenylistPrefixes = Array.Empty<string>();
        // OmniSetting KliveAPIAllowPlainHttpFromInternet (off): answer every route over plain HTTP from public addresses.
        private volatile bool allowPlainHttpFromInternet;

        // ── Watchdog diagnostics ──
        // Temporary instrumentation to find why /ping can cross the watchdog's 10s
        // timeout while the rest of the process keeps logging. These are cheap, lock-free
        // signals sampled when a ping fails so the failure category is unambiguous:
        //   • _pingsServed advancing during a failed window  => server answered, the
        //     watchdog's own continuation was starved (thread-pool), not the API.
        //   • _pingsServed flat + stale last-accept          => listen loop wedged / listener down.
        //   • high _inFlightRequests + slow-request logs      => a real handler is hogging the pipeline.
        private long _pingsServed;
        private int _inFlightRequests;
        private long _lastContextAcceptedUtcTicks;
        private long _lastRequestCompletedUtcTicks;
        // Last time a faulting OmniDefence gate was logged (Environment.TickCount64), so a broken
        // gate logs once a minute instead of once per request.
        private long _lastGateFaultLogTicks = -60_000;
        // Requests slower than this get a one-line log with a runtime-health snapshot.
        private const int SlowRequestLogThresholdMs = 3000;
        private Thread? _healthHeartbeatThread;

        private CertificateInstaller certInstaller;
        public KliveAPI()
        {
            name = "KliveAPI";
            threadAnteriority = ThreadAnteriority.Critical;
            ControllerLookup = new ConcurrentDictionary<string, RouteInfo>(StringComparer.OrdinalIgnoreCase);
            AdditionalMethodRoutes = new ConcurrentDictionary<string, RouteInfo>(StringComparer.OrdinalIgnoreCase);
            WebSocketRouteLookup = new ConcurrentDictionary<string, WebSocketRouteInfo>(StringComparer.OrdinalIgnoreCase);
        }
        protected override async void ServiceMain()
        {
            ServiceQuitRequest += KliveAPI_ServiceQuitRequest;
            CancellationToken stopping = cancellationToken.Token;

            // A failed start (http.sys still holding :443 after a restart, the PFX or netsh step
            // throwing) used to log once and return: no listener, no watchdog, and the service still
            // reported active, so every route stayed down until a manual restart. It now retries
            // with backoff until the listener is up or the service is stopped.
            for (int attempt = 1; ; attempt++)
            {
                HttpListener? started = null;
                try
                {
                    started = await StartListeningAsync(stopping);
                    if (!TryPublishListener(started, stopping)) return;
                    break;
                }
                catch (Exception ex)
                {
                    // Only this attempt's own listener: the field may hold the one of a newer start.
                    try { started?.Close(); } catch { }
                    if (stopping.IsCancellationRequested) return;
                    TimeSpan wait = StartRetryDelay(attempt);
                    _ = ServiceLogError(ex, $"KliveAPI failed to start (attempt {attempt}); retrying in {wait.TotalSeconds:F0} s.");
                    if (attempt == 1 || attempt % 10 == 0)
                        TellKlives($"KliveAPI failed to start (attempt {attempt}); retrying every few minutes until it does. Error Info: ", ex);
                    try { await Task.Delay(wait, stopping); }
                    catch (OperationCanceledException) { return; }
                    catch (ObjectDisposedException) { return; }
                }
            }

            try
            {
                StartServerListenLoops();
                //Create profile manager
                CreateAndStartService(new KMProfileManager());
                profileManager = (KMProfileManager)(await GetServicesByType<KMProfileManager>())[0];

                //Create KliveLink remote administration service
                CreateAndStartService(new KliveLink.KliveLinkService(this));
                CreateAndStartService(new KliveLink.KliveLinkV2Service(this));

                CreateMetaKLIVEAPIRoutes();
            }
            catch (Exception ex)
            {
                _ = ServiceLogError(ex, "KliveAPI Failed!");
                TellKlives("KliveAPI Failed to start! Error Info: ", ex);
            }

            if (stopping.IsCancellationRequested) return;
            // The listener is up: keep it watched whatever the steps above did.
            StartWatchdog();
            StartResponseCacheConfigWatcher();
            StartHealthHeartbeat();
        }

        /// <summary>
        /// Sends Klives a Discord notice without waiting for it. The bot's send waits, with no limit, for
        /// a client that may never connect, so awaiting it would stop the start retries and the watchdog.
        /// </summary>
        private void TellKlives(string message, Exception ex) => _ = Task.Run(async () =>
        {
            try { await ExecuteServiceMethod<KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", message + new ErrorInformation(ex).FullFormattedMessage); }
            catch { }
        });

        // Held while the live listener is put in place or taken down, so a start that is being
        // stopped can neither bring the API back nor touch the listener of the start that follows.
        private readonly object listenerGate = new();

        /// <summary>
        /// Makes a started listener the live one and lets the accept loops run (only now, so loops left
        /// from before a restart stop instead of spinning). If the service was stopped meanwhile, closes
        /// it and returns false.
        /// </summary>
        internal bool TryPublishListener(HttpListener started, CancellationToken stopping)
        {
            lock (listenerGate)
            {
                if (!stopping.IsCancellationRequested)
                {
                    listener = started;
                    ContinueListenLoop = true;
                    return true;
                }
            }
            try { started.Close(); } catch { }
            return false;
        }

        /// <summary>15 s, 30 s, 1, 2 and 4 minutes, then every 5 minutes.</summary>
        internal static TimeSpan StartRetryDelay(int attempt)
            => TimeSpan.FromSeconds(Math.Min(300, 15 * Math.Pow(2, Math.Clamp(attempt - 1, 0, 5))));

        /// <summary>
        /// Everything a start needs before requests can be accepted; returns the started listener, not yet
        /// published. Safe to run again after a failure, and stops at the next step once the service is stopping.
        /// </summary>
        private async Task<HttpListener> StartListeningAsync(CancellationToken stopping)
        {
            var statistics = new KliveApiStatisticsStore(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAPIStatisticsFile));
            await statistics.InitializeAsync();
            stopping.ThrowIfCancellationRequested();
            apiStatistics = statistics;
            StartTelemetry();

            ServiceLog($"Checking SSL Certificates ");
            await CheckForSSLCertificate(stopping);
            stopping.ThrowIfCancellationRequested();
            await LinkSSLCertificate(certInstaller.rootAuthorityPfxPath);

            HttpListener started = await StartListenerWithRetry(CreateConfiguredListener, stopping);

            ServiceLog($"Listening on: {string.Join(", ", started.Prefixes)}");

            // http.sys negotiates TLS 1.3 (saves 1 RTT on cold connections) only on
            // Windows 11 / Server 2022+ (build >= 20348). Log so a stuck-on-TLS-1.2
            // server is diagnosable without guessing.
            int osBuild = Environment.OSVersion.Version.Build;
            ServiceLog(osBuild >= 20348
                ? $"OS build {osBuild}: http.sys TLS 1.3 supported (verify with openssl s_client -tls1_3)."
                : $"OS build {osBuild}: http.sys TLS 1.3 NOT supported — cold connections stay on TLS 1.2 (2-RTT handshake) until OS upgrade.");
            return started;
        }

        /// <summary>
        /// Builds a fresh <see cref="HttpListener"/> with KliveAPI's HTTP + HTTPS prefixes.
        /// Kept in one place so <see cref="StartListenerWithRetry"/> can rebuild an identical
        /// listener after disposing a stale one.
        /// </summary>
        private HttpListener CreateConfiguredListener()
        {
            var l = new HttpListener();
            //l.Prefixes.Add($"https://+:{apiPORT}/");
            l.Prefixes.Add($"http://+:{apiHTTPPORT}/");
            l.Prefixes.Add($"https://+:{apiPORT}/");
            return l;
        }

        /// <summary>
        /// Starts a new listener from <paramref name="create"/>, tolerating the http.sys "conflicts with an existing
        /// registration on the machine" failure (Win32 ERROR_ALREADY_EXISTS / ERROR_SHARING_VIOLATION).
        /// That conflict is almost always a previous KliveAPI listener whose "https://+:443/" URL
        /// registration has not been released yet — after a crash-restart of this Critical service or
        /// an ungraceful process exit. Each retry fully disposes the stale listener (Close() releases
        /// the http.sys URL group; a bare Stop() does not) and rebuilds a fresh one, with a short
        /// backoff to give http.sys time to drop the old registration. Non-conflict failures
        /// (e.g. ERROR_ACCESS_DENIED) are rethrown immediately since retrying cannot fix them.
        /// Works only on listeners it created itself, and throws once <paramref name="stopping"/> is cancelled.
        /// </summary>
        internal async Task<HttpListener> StartListenerWithRetry(Func<HttpListener> create, CancellationToken stopping)
        {
            const int maxAttempts = 6;
            const int backoffMs = 2500;

            for (int attempt = 1; ; attempt++)
            {
                stopping.ThrowIfCancellationRequested();
                HttpListener candidate = create();
                try
                {
                    candidate.Start();
                    return candidate;
                }
                catch (HttpListenerException ex) when (
                    ex.NativeErrorCode == 183 /* ERROR_ALREADY_EXISTS */ ||
                    ex.NativeErrorCode == 32  /* ERROR_SHARING_VIOLATION */)
                {
                    _ = ServiceLogError(ex, $"HttpListener.Start() failed — a prefix conflicts with an existing " +
                        $"registration (attempt {attempt}/{maxAttempts}). A previous listener has likely not released " +
                        $"the URL yet; disposing it and retrying in {backoffMs}ms.");

                    try { candidate.Close(); } catch { }

                    if (attempt >= maxAttempts) throw;
                }
                catch
                {
                    try { candidate.Close(); } catch { }
                    throw;
                }
                await Task.Delay(backoffMs, stopping);
            }
        }

        private async void CreateMetaKLIVEAPIRoutes()
        {
            await CreateRoute("/redirect", HandleRedirectRequest, HttpMethod.Get, Perms.Public);
            await CreateRoute("/ping", async (req) =>
            {
                // Counts pings the handler actually served — the watchdog compares this
                // across a failed ping to tell "server answered but client starved" apart
                // from "server never processed it".
                //
                // Never cache this: a served-from-cache "Pong" is proof of nothing. The
                // watchdog would read liveness from a process that had stopped running
                // handlers, and _pingsServed would stop advancing under it.
                CacheDeps.MarkUncacheable("liveness probe");
                Interlocked.Increment(ref _pingsServed);
                await req.ReturnResponse("Pong", "text/html");
            }, HttpMethod.Get, Perms.Public);
            await CreateRoute("/", async (req) =>
            {
                await req.ReturnResponse(RootLandingText, "text/plain");
            }, HttpMethod.Get, Perms.Public);
            await CreateRoute("/allRoutes", async (req) =>
            {
                // A projection: the raw route table holds delegates and internals.
                var routes = DescribeRoutes().Select(r => new
                {
                    path = r.Path,
                    method = r.Method,
                    kind = r.Kind,
                    permission = r.Permission.Key,
                    permissionTitle = r.Permission.Title,
                });
                await req.ReturnResponse(JsonConvert.SerializeObject(routes), "application/json");
            }, HttpMethod.Get, SystemPerms.ApiRoutesRead);
            // One round-trip for what used to be N parallel dashboard GETs.
            // Guest (not Anybody) so a stale-cookie call fails once at pipeline
            // level (smart-tarpit fast-fail) instead of N per-item 401s.
            await CreateBufferedRoute("/batch", HandleBatchRequest, HttpMethod.Post, Perms.SignedIn, 64 * 1024);
            // ?days=N limits dailyHistory to the most recent N days (the store keeps every day it has seen).
            await CreateRoute("/KliveAPI/Statistics", async (req) =>
            {
                int? historyDays = int.TryParse(req.userParameters["days"], out int parsedDays) && parsedDays > 0 ? parsedDays : null;
                await req.ReturnResponse(JsonConvert.SerializeObject(apiStatistics?.GetSummary(historyDays) ?? new
                {
                    lifetime = new
                    {
                        totalRequests = 0,
                        successfulRequests = 0,
                        clientErrorRequests = 0,
                        serverErrorRequests = 0,
                        notFoundRequests = 0,
                        unauthorizedRequests = 0,
                        avgResponseMs = 0,
                        maxResponseMs = 0,
                        availabilityPct = 100,
                        lastRequestAt = (DateTime?)null
                    },
                    historyWindow = new
                    {
                        firstDay = (string?)null,
                        lastDay = (string?)null,
                        totalDays = 0
                    },
                    dailyHistory = Array.Empty<object>(),
                    topRoutes = Array.Empty<object>(),
                    slowestRoutes = Array.Empty<object>()
                }), "application/json");
            }, HttpMethod.Get, SystemPerms.StatusView);

            // Response-cache observability + manual controls (Klives-only). The stats
            // route reads no tracked store, so it is never itself cached.
            await CreateRoute("/KliveAPI/cache/stats", async (req) =>
            {
                await req.ReturnResponse(JsonConvert.SerializeObject(new
                {
                    enabled = cacheEnabled,
                    denylistPrefixes = cacheDenylistPrefixes,
                    cache = responseCache.GetStatsSnapshot()
                }), "application/json");
            }, HttpMethod.Get, SystemPerms.ApiCacheManage);

            await CreateRoute("/KliveAPI/cache/clear", async (req) =>
            {
                responseCache.Clear();
                await req.ReturnResponse(JsonConvert.SerializeObject(new { cleared = true }), "application/json");
            }, HttpMethod.Post, SystemPerms.ApiCacheManage);

            await TelemetryRoutes.RegisterAsync(this, () => telemetry, () => telemetryDb, () => telemetryTraceViews,
                route => ControllerLookup.TryGetValue(route, out RouteInfo info) ? info.normalizedMethod : null);
        }

        /// <summary>
        /// A plain 302 to this site or the website only. The target used to be pasted into an inline
        /// script, so any link could run script on this origin or bounce a visitor to any site.
        /// </summary>
        internal static async Task HandleRedirectRequest(UserRequest req)
        {
            string? target = SafeRedirectTarget(req.userParameters.Get("redirectURL"));
            if (target == null)
            {
                await req.ReturnResponse(JsonConvert.SerializeObject(new { error = "redirectURL must be a path on this site or a Klives Management address." }),
                    "application/json", null, HttpStatusCode.BadRequest);
                return;
            }
            await req.ReturnResponse("Redirecting", "text/plain",
                new NameValueCollection { { "Location", target }, { "Cache-Control", "no-store" } }, HttpStatusCode.Redirect);
        }

        private TelemetryDb? telemetryDb;
        private TelemetryTraceViews? telemetryTraceViews;
        private TelemetryExemplarViews? telemetryExemplarViews;

        /// <summary>
        /// Creates (once per service start) the telemetry engine, its SQLite store and the
        /// runtime sampler. Failures degrade to "no telemetry", never to a failed API start.
        /// </summary>
        private void StartTelemetry()
        {
            try
            {
                StopTelemetry();
                try
                {
                    telemetryDb = new TelemetryDb(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAPITelemetryDbFile));
                }
                catch (Exception ex)
                {
                    telemetryDb = null;
                    ServiceLogError(ex, "Telemetry database unavailable; running telemetry in memory only.");
                }
                telemetry = new ApiTelemetry(telemetryOptions, telemetryDb, OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAPIStatisticsFile))
                {
                    Log = msg => _ = ServiceLog(msg),
                };
                if (telemetryDb != null)
                {
                    telemetryExemplarViews = new TelemetryExemplarViews(telemetryDb, () => telemetry?.NowMs() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    telemetry.SetExemplarViews(telemetryExemplarViews);
                }
                telemetry.Start();
                if (telemetryDb != null)
                    telemetryTraceViews = new TelemetryTraceViews(telemetryDb, () => telemetry?.NowMs() ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                runtimeSampler = new RuntimeSampler(telemetry, new RuntimeSampler.Inputs
                {
                    InFlight = () => Volatile.Read(ref _inFlightRequests),
                    AcceptsTotal = () => Interlocked.Read(ref _acceptsTotal),
                    CacheEntries = () => responseCache.EntryCount,
                    CacheBytes = () => responseCache.TotalBytes,
                });
                runtimeSampler.Start();
            }
            catch (Exception ex)
            {
                telemetry = null;
                ServiceLogError(ex, "Failed to start KliveAPI telemetry; continuing without it.");
            }
        }

        private void StopTelemetry()
        {
            try { runtimeSampler?.Stop(); } catch { }
            try { telemetry?.Stop(); } catch { }
            try { telemetryTraceViews?.Dispose(); } catch { }
            try { telemetryExemplarViews?.Dispose(); } catch { }
            runtimeSampler = null;
            telemetryTraceViews = null;
            telemetryExemplarViews = null;
        }

        /// <summary>
        /// Dispatches a JSON array of GET sub-requests through the existing route
        /// handlers and returns their combined responses, collapsing what used to
        /// be N parallel browser fetches (and N connection/preflight round-trips)
        /// into a single request. Each sub-request is permission-checked and
        /// isolated individually; a failing item never fails the whole batch.
        /// Body shape: [{"path":"/route?query"}, ...] (bare-string items accepted too).
        /// </summary>
        private async Task HandleBatchRequest(UserRequest req)
        {
            const int MaxItems = 20;
            const int MaxBodyBytes = 64 * 1024;

            if ((req.userMessageBytes?.Length ?? 0) > MaxBodyBytes)
            {
                await req.ReturnResponse(JsonConvert.SerializeObject(new { error = "Batch body too large." }), "application/json", null, (HttpStatusCode)413);
                return;
            }

            List<string> paths = new();
            try
            {
                var token = JToken.Parse(req.userMessageContent ?? string.Empty);
                if (token is JArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item.Type == JTokenType.String) paths.Add(item.ToString());
                        else if (item is JObject obj && obj["path"] != null) paths.Add(obj["path"].ToString());
                    }
                }
            }
            catch
            {
                await req.ReturnResponse(JsonConvert.SerializeObject(new { error = "Invalid batch body; expected a JSON array." }), "application/json", null, HttpStatusCode.BadRequest);
                return;
            }

            if (paths.Count == 0)
            {
                await req.ReturnResponse("[]", "application/json");
                return;
            }
            if (paths.Count > MaxItems)
            {
                await req.ReturnResponse(JsonConvert.SerializeObject(new { error = $"Batch limited to {MaxItems} items." }), "application/json", null, HttpStatusCode.BadRequest);
                return;
            }

            var results = new JObject[paths.Count];
            var tasks = new Task[paths.Count];
            using var fanOut = req.Trace?.Span("batch-fanout");
            for (int i = 0; i < paths.Count; i++)
            {
                int index = i;
                string rawPath = paths[i];
                // Task.Run so sub-requests run in parallel like today's browser burst
                // (handlers with synchronous prologues don't serialise each other).
                tasks[i] = Task.Run(async () => { results[index] = await ExecuteBatchItem(req, rawPath); });
            }
            await Task.WhenAll(tasks);

            var response = new JArray();
            foreach (var r in results) response.Add(r);
            await req.ReturnResponse(response.ToString(Formatting.None), "application/json");
        }

        private async Task<JObject> ExecuteBatchItem(UserRequest batchReq, string rawPath)
        {
            var result = new JObject { ["path"] = rawPath ?? "" };
            try
            {
                if (string.IsNullOrWhiteSpace(rawPath)) return BatchError(result, 400, "Empty path.");

                string pathPart = rawPath;
                string queryPart = "";
                int q = rawPath.IndexOf('?');
                if (q >= 0)
                {
                    pathPart = rawPath[..q];
                    queryPart = rawPath[(q + 1)..];
                }

                string normalized = NormalizeRoute(pathPart);
                // A batch uses the outer request's connection and audit policy. Keep
                // secret-setting requests on the dedicated, TLS-only pipeline.
                if (IsSensitiveSettingsRoute(normalized))
                    return BatchError(result, 400, "OmniSettings routes must be requested directly over HTTPS.");
                if (string.Equals(normalized, "/batch", StringComparison.OrdinalIgnoreCase))
                    return BatchError(result, 400, "Nested /batch is not allowed.");

                if (!ControllerLookup.TryGetValue(normalized, out RouteInfo firstRoute))
                    return BatchError(result, 404, "Route not found.");
                RouteInfo routeInfo = ResolveMethodRoute(normalized, firstRoute, "GET");
                if (routeInfo.requestBodyMode == RequestBodyMode.Streaming)
                    return BatchError(result, 400, "Streaming routes cannot run inside /batch.");
                if (routeInfo.normalizedMethod != "GET")
                    return BatchError(result, 405, "Only GET routes may be batched.");

                // Permission — the same evaluator as direct requests (auth-bypass guard).
                var access = AccessEvaluator.Evaluate(batchReq.user, routeInfo.permission);
                if (!access.Allowed)
                {
                    int deniedStatus = access.IsAuthenticationFailure ? 401 : 403;
                    RecordBatchActivity(batchReq, normalized, routeInfo.permission, deniedStatus, 0, access.Reason.ToString());
                    result["status"] = deniedStatus;
                    result["ok"] = false;
                    result["contentType"] = "application/json";
                    result["body"] = BuildDenialBody(access, normalized, batchReq.user);
                    return result;
                }
                TryGetDefence()?.NoteBatchRoute(OmniDefenceService.ExtractClientIp(batchReq.req), normalized);

                NameValueCollection subParams = string.IsNullOrEmpty(queryPart)
                    ? new NameValueCollection()
                    : HttpUtility.ParseQueryString(queryPart);

                // Batch sub-requests share the direct-GET cache: a hit skips execution
                // entirely (collapsing to a dictionary lookup), and a fill warmed by
                // one path accelerates the other.
                // Each item gets its own child trace (real timing, incl. cache-hit lookups)
                // so per-route analytics see batched calls without double-counting global
                // throughput (the outer /batch request is the one global request).
                RequestTrace? itemTrace = batchReq.trace != null ? RequestTrace.StartNow(TelemetryStage.CacheLookup) : null;
                if (itemTrace != null)
                {
                    itemTrace.ViaBatch = true;
                    itemTrace.ParentTraceId = batchReq.trace!.TraceId;
                    itemTrace.Route = normalized;
                    itemTrace.Method = "GET";
                    itemTrace.Matched = true;
                    itemTrace.Origin = batchReq.trace.Origin;
                    itemTrace.ProfileId = batchReq.user?.UserID;
                    itemTrace.ProfileName = batchReq.user?.Name;
                    itemTrace.InFlightAtStart = Volatile.Read(ref _inFlightRequests);
                    RequestTrace.Current = itemTrace;
                }
                var itemClock = Stopwatch.StartNew();
                void RecordItem(int status)
                {
                    RecordBatchActivity(batchReq, normalized, routeInfo.permission, status, itemClock.Elapsed.TotalMilliseconds, null);
                    if (itemTrace == null) return;
                    itemTrace.StatusCode = status;
                    itemTrace.Enter(TelemetryStage.Teardown);
                    telemetry?.Record(itemTrace);
                }

                bool cacheable = cacheEnabled && !IsRouteDenylisted(normalized);
                string? cacheKey = cacheable
                    ? ResponseCache.BuildKey(normalized, subParams, batchReq.user?.UserID)
                    : null;
                if (cacheKey != null)
                {
                    CacheEntry? hit = responseCache.TryGetValid(cacheKey);
                    if (hit != null)
                    {
                        responseCache.RecordHit(normalized);
                        apiStatistics?.RecordRequest(normalized, "GET", hit.StatusCode, TimeSpan.Zero, true);
                        if (itemTrace != null)
                        {
                            itemTrace.Cache = TelemetryCacheStatus.Hit;
                            itemTrace.ResponseRawBytes = itemTrace.ResponseBytes = hit.RawBody.Length;
                        }
                        RecordItem(hit.StatusCode);
                        return BuildBatchResultFromParts(result, hit.StatusCode, hit.ContentType, hit.RawBody);
                    }
                    responseCache.RecordMiss(normalized);
                    if (itemTrace != null) itemTrace.Cache = TelemetryCacheStatus.Miss;
                }

                // Sub-request is a copy of the batch request writing into a capture buffer.
                UserRequest sub = batchReq;
                sub.route = normalized;
                sub.userParameters = subParams;
                sub.userMessageBytes = Array.Empty<byte>();
                sub.userMessageContent = string.Empty;
                sub.capture = new CapturedResponse();
                sub.permission = routeInfo.permission;
                sub.trace = itemTrace;
                itemTrace?.Enter(TelemetryStage.Handler);

                var itemStopwatch = Stopwatch.StartNew();
                DependencyScope? scope = cacheable ? CacheDeps.OpenScope() : null;
                try
                {
                    await routeInfo.action(sub);
                }
                finally
                {
                    if (scope != null) CacheDeps.Seal(scope);
                }
                itemStopwatch.Stop();

                if (!sub.capture.Completed)
                {
                    apiStatistics?.RecordRequest(normalized, "GET", 500, itemStopwatch.Elapsed, true);
                    RecordItem(500);
                    return BatchError(result, 500, "Handler did not produce a response.");
                }

                apiStatistics?.RecordRequest(normalized, "GET", sub.capture.StatusCode, itemStopwatch.Elapsed, true);
                RecordItem(sub.capture.StatusCode);

                if (cacheKey != null && scope != null)
                {
                    try
                    {
                        responseCache.TryStoreFromParts(cacheKey, sub.capture.StatusCode, sub.capture.ContentType,
                            sub.capture.Headers, sub.capture.Body, sub.capture.IsBinary, scope);
                    }
                    catch { /* storing must never affect the batch response */ }
                }

                return BuildBatchResultFromParts(result, sub.capture.StatusCode, sub.capture.ContentType, sub.capture.Body);
            }
            catch (Exception ex)
            {
                // As for a direct request: the exception text stays in the log, the caller gets an id.
                string errorId = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                _ = ServiceLogError(ex, $"Error processing batch item: {NormalizeRoute(rawPath ?? "")} [error {errorId}]");
                return BatchError(result, 500, "Something went wrong on the server. Quote error " + errorId + " when reporting it.");
            }
        }

        private static JObject BuildBatchResultFromParts(JObject result, int status, string contentType, byte[] body)
        {
            result["status"] = status;
            result["ok"] = status is >= 200 and < 300;
            result["contentType"] = contentType;
            string text = Encoding.UTF8.GetString(body ?? Array.Empty<byte>());
            if (contentType != null
                && contentType.Contains("application/json", StringComparison.OrdinalIgnoreCase)
                && OmniPaths.IsValidJson(text))
            {
                result["body"] = new JRaw(text);
            }
            else
            {
                result["body"] = text;
            }
            return result;
        }

        /// <summary>One activity row per /batch item, so the profile console sees what a dashboard actually loaded.</summary>
        private void RecordBatchActivity(UserRequest batchReq, string route, PermissionDef permission, int status, double durationMs, string? denyReason)
        {
            var manager = profileManager;
            if (manager == null || batchReq.user == null) return;
            try
            {
                string? page = batchReq.req?.Headers["X-Klive-Page"] ?? batchReq.req?.Headers["Referer"];
                manager.RecordRequest(batchReq.user, batchReq.session, "GET", route, permission, status, durationMs,
                    OmniDefenceService.ExtractClientIp(batchReq.req), page, denyReason, viaBatch: true);
            }
            catch { /* activity must never affect the batch */ }
        }

        private static JObject BatchError(JObject result, int status, string message)
        {
            result["status"] = status;
            result["ok"] = false;
            result["contentType"] = "application/json";
            result["body"] = new JObject { ["error"] = message };
            return result;
        }

        private async void StartWatchdog()
        {
            // Ensure the omnisetting exists with its default value so it is discoverable
            // from the omnisettings UI as soon as KliveAPI starts.
            try { await GetBoolOmniSetting("KliveAPIWatchdogEnabled", defaultValue: true); }
            catch { /* settings manager may not yet be ready; ignore */ }

            using System.Net.Http.HttpClient client = new System.Net.Http.HttpClient();
            client.Timeout = TimeSpan.FromSeconds(10);
            await Task.Delay(15000); // Give the API time to initialize

            int consecutiveFailures = 0;
            const int FailureThresholdBeforeRestart = 3;

            while (ContinueListenLoop)
            {
                bool watchdogEnabled = true;
                try { watchdogEnabled = await GetBoolOmniSetting("KliveAPIWatchdogEnabled", defaultValue: true); }
                catch { /* if the settings manager fails, fall back to enabled */ }

                if (!watchdogEnabled)
                {
                    consecutiveFailures = 0;
                    try { await Task.Delay(30000, cancellationToken.Token); }
                    catch (TaskCanceledException) { return; }
                    catch (ObjectDisposedException) { return; }
                    continue;
                }

                long pingsBefore = Interlocked.Read(ref _pingsServed);
                try
                {
                    var response = await client.GetAsync($"http://127.0.0.1:{apiHTTPPORT}/ping");
                    response.EnsureSuccessStatusCode();
                    consecutiveFailures = 0;
                }
                catch (Exception ex)
                {
                    if (!ContinueListenLoop) return;

                    consecutiveFailures++;
                    long pingsDuring = Interlocked.Read(ref _pingsServed) - pingsBefore;
                    await ServiceLogError(ex, $"Watchdog ping failed ({consecutiveFailures}/{FailureThresholdBeforeRestart}). " +
                        $"pingsServedDuringFailedWindow={pingsDuring}. {CaptureRuntimeHealth()}");

                    if (consecutiveFailures >= FailureThresholdBeforeRestart)
                    {
                        await ServiceLogError(ex, "Watchdog detected API is unresponsive across multiple consecutive checks. Restarting API service...");
                        // The restarted service retries its own start until the listener is up and
                        // then runs a new watchdog. Only a restart that could not be issued keeps this one.
                        bool restarted = false;
                        try { restarted = await RestartService(); } catch { }
                        if (restarted) return;
                        consecutiveFailures = 0;
                    }
                }

                try
                {
                    await Task.Delay(30000, cancellationToken.Token);
                }
                catch (TaskCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
            }
        }

        /// <summary>
        /// Takes a health snapshot once a minute from a DEDICATED OS thread (never the
        /// thread pool), so it keeps working even when the pool is fully starved — the
        /// prime suspect for "API stops responding after a while". The trajectory of
        /// inFlight / worker-threads-available / heapMB across the minutes leading up to
        /// the failure is what pins the cause. Guarded so a graceful restart reuses the
        /// single long-lived thread instead of spawning duplicates.
        ///
        /// The snapshot is logged every minute only while something looks strained, and every
        /// quarter of an hour otherwise. Logged unconditionally it was 1,440 lines a day in a log
        /// that keeps 4,000: on a quiet day most of the buffer was heartbeats, and the errors
        /// people open the log for had been pushed out after about twelve hours.
        /// </summary>
        private void StartHealthHeartbeat()
        {
            if (_healthHeartbeatThread is { IsAlive: true }) return;
            _healthHeartbeatThread = new Thread(() =>
            {
                DateTime lastLoggedUtc = DateTime.MinValue;
                while (ContinueListenLoop)
                {
                    try
                    {
                        ThreadPool.GetAvailableThreads(out int workersAvailable, out _);
                        if (HeartbeatWorthLogging(Volatile.Read(ref _inFlightRequests), ThreadPool.PendingWorkItemCount,
                                workersAvailable, DateTime.UtcNow - lastLoggedUtc))
                        {
                            lastLoggedUtc = DateTime.UtcNow;
                            _ = ServiceLog($"[watchdog-diag heartbeat] {CaptureRuntimeHealth()}");
                        }
                    }
                    catch { }
                    try { Thread.Sleep(60000); }
                    catch (ThreadInterruptedException) { return; }
                }
            })
            { IsBackground = true, Name = "KliveAPI_HealthHeartbeat" };
            _healthHeartbeatThread.Start();
        }

        internal static readonly TimeSpan QuietHeartbeatEvery = TimeSpan.FromMinutes(15);

        /// <summary>
        /// Whether this minute's heartbeat belongs in the log: always when requests are piling up or
        /// the pool is running out of threads, otherwise only once the quiet interval has passed.
        /// </summary>
        internal static bool HeartbeatWorthLogging(int inFlight, long pendingWork, int workersAvailable, TimeSpan sinceLastLogged)
            => sinceLastLogged >= QuietHeartbeatEvery || inFlight >= 25 || pendingWork >= 200 || workersAvailable < 8;

        /// <summary>
        /// Cheap, lock-free snapshot of process/runtime health formatted for a single log
        /// line. The three watchdog hypotheses read straight off it:
        ///   • workerThreadsAvail near 0 + high pendingWorkItems => thread-pool starvation
        ///     (the watchdog's own GetAsync continuation can't run; the API may be fine).
        ///   • sinceLastAccept large + listening=true            => listen loop wedged.
        ///   • high inFlight + coincident slow-request logs       => a handler hogging the pipeline.
        /// </summary>
        private string CaptureRuntimeHealth()
        {
            try
            {
                ThreadPool.GetAvailableThreads(out int availWorker, out int availIo);
                ThreadPool.GetMaxThreads(out int maxWorker, out int maxIo);
                long pending = ThreadPool.PendingWorkItemCount;
                int poolThreads = ThreadPool.ThreadCount;
                int inFlight = Volatile.Read(ref _inFlightRequests);

                long acceptTicks = Interlocked.Read(ref _lastContextAcceptedUtcTicks);
                long completeTicks = Interlocked.Read(ref _lastRequestCompletedUtcTicks);
                string sinceAccept = acceptTicks == 0 ? "n/a"
                    : $"{(DateTime.UtcNow - new DateTime(acceptTicks, DateTimeKind.Utc)).TotalMilliseconds:F0}ms";
                string sinceComplete = completeTicks == 0 ? "n/a"
                    : $"{(DateTime.UtcNow - new DateTime(completeTicks, DateTimeKind.Utc)).TotalMilliseconds:F0}ms";

                bool listening = false;
                try { listening = listener?.IsListening ?? false; } catch { }

                return $"[health] inFlight={inFlight}, poolThreads={poolThreads}, "
                    + $"workerThreadsAvail={availWorker}/{maxWorker}, ioThreadsAvail={availIo}/{maxIo}, "
                    + $"pendingWorkItems={pending}, sinceLastAccept={sinceAccept}, "
                    + $"sinceLastRequestDone={sinceComplete}, listening={listening}, "
                    + $"gc(g0={GC.CollectionCount(0)},g1={GC.CollectionCount(1)},g2={GC.CollectionCount(2)}), "
                    + $"heapMB={GC.GetTotalMemory(false) / (1024 * 1024)}";
            }
            catch (Exception ex)
            {
                return $"[health-unavailable: {ex.Message}]";
            }
        }

        private void KliveAPI_ServiceQuitRequest()
        {
            ServiceLog("Stopping KliveAPI listener, as service is quitting.");
            lock (listenerGate)
            {
                ContinueListenLoop = false;
                // Close() (not just Stop()) so http.sys fully releases the URL group. A bare Stop()
                // can leave the "https://+:443/" registration lingering, which then makes the next
                // start (e.g. a crash-restart of this Critical service) fail with
                // "conflicts with an existing registration on the machine".
                try { listener.Close(); } catch { }
            }
            StopTelemetry();
            // The statistics file is only written every so often: save what the interval is still holding.
            try { _ = apiStatistics?.FlushAsync(); } catch { }
        }

        private async Task CheckForSSLCertificate(CancellationToken stopping)
        {
            certInstaller = new(this);
            await SetAsideUnusablePfxFilesAsync(certInstaller.rootAuthorityPfxPath, TimeSpan.FromSeconds(2), stopping);
            if (!(await certInstaller.IsCertificateCreated()))
            {
                await certInstaller.CreateInstallCert(10, GetPfxPassword(), "KliveAPI");
            }

        }

        // The password every PFX was written with before it was generated per machine. It is in the
        // public source, so it is only used to open such a file once and write it again under the new one.
        private const string LegacyPfxPassword = "klives";
        private static readonly byte[] PfxPasswordEntropy = Encoding.UTF8.GetBytes("KliveAPI PFX password");
        private readonly object pfxPasswordGate = new();
        private string? pfxPassword;

        /// <summary>Holds the PFX password, DPAPI-protected for this machine, next to the certificates.</summary>
        internal string pfxPasswordPath = Path.Combine(CertificateInstaller.saveDir, "KliveAPI.pfx.key");

        /// <summary>
        /// The password that protects KliveAPI's PFX files: random, made on first use and kept
        /// DPAPI-protected, so a copy of the certificate folder (a backup, a share, an agent's file read)
        /// no longer opens with a password published in the repository.
        /// </summary>
        private string GetPfxPassword()
        {
            lock (pfxPasswordGate)
            {
                if (pfxPassword != null) return pfxPassword;
                string path = pfxPasswordPath;
                if (File.Exists(path))
                {
                    // Never replaced here when it cannot be read: see SetAsideUnusablePfxFilesAsync.
                    byte[] stored = ProtectedData.Unprotect(File.ReadAllBytes(path), PfxPasswordEntropy, DataProtectionScope.LocalMachine);
                    return pfxPassword = Encoding.UTF8.GetString(stored);
                }
                string fresh = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                WriteFileDurably(path, ProtectedData.Protect(Encoding.UTF8.GetBytes(fresh), PfxPasswordEntropy, DataProtectionScope.LocalMachine));
                return pfxPassword = fresh;
            }
        }

        /// <summary>
        /// Clears the way for a new certificate when the stored password is lost: DPAPI data cannot be read
        /// after a Windows reinstall or on another machine, and every start would fail on it for good. The
        /// key file is renamed, and so is the PFX unless the legacy password still opens it. Nothing is
        /// deleted. A file that is only locked right now is left for a later start.
        /// </summary>
        internal async Task SetAsideUnusablePfxFilesAsync(string pfxPath, TimeSpan retryDelay, CancellationToken stopping = default)
        {
            if (pfxPassword != null) return;
            Exception? keyFault = null;
            if (File.Exists(pfxPasswordPath))
            {
                // Read three times, so a passing DPAPI fault does not cost a working certificate.
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        GetPfxPassword();
                        return;
                    }
                    catch (CryptographicException ex) { keyFault = ex; }
                    catch (Exception ex)
                    {
                        _ = ServiceLogError(ex, "The stored PFX password could not be read; trying again at the next start.");
                        return;
                    }
                    if (attempt >= 3) break;
                    await Task.Delay(retryDelay, stopping);
                }
            }

            string suffix = ".unusable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            if (File.Exists(pfxPath))
            {
                byte[] pfx;
                try { pfx = File.ReadAllBytes(pfxPath); }
                catch (Exception ex)
                {
                    _ = ServiceLogError(ex, $"{Path.GetFileName(pfxPath)} could not be read; trying again at the next start.");
                    return;
                }
                if (!OpensWith(pfx, LegacyPfxPassword))
                {
                    File.Move(pfxPath, pfxPath + suffix);
                    _ = ServiceLogError($"{Path.GetFileName(pfxPath)} cannot be opened because its password is lost (key file missing, or from another Windows installation). " +
                        $"It was renamed to {Path.GetFileName(pfxPath)}{suffix} and a new certificate will be created.");
                }
            }
            if (keyFault != null)
            {
                File.Move(pfxPasswordPath, pfxPasswordPath + suffix);
                _ = ServiceLogError(keyFault, $"{Path.GetFileName(pfxPasswordPath)} cannot be decrypted on this machine. It was renamed to {Path.GetFileName(pfxPasswordPath)}{suffix} and a new password will be generated.");
            }
        }

        private static bool OpensWith(byte[] pfx, string password)
        {
            if (pfx.Length == 0) return false;
            foreach (var flags in new[] { X509KeyStorageFlags.EphemeralKeySet, X509KeyStorageFlags.UserKeySet })
            {
                try
                {
                    using var probe = new X509Certificate2(pfx, password, flags);
                    return true;
                }
                catch (CryptographicException) { }
            }
            return false;
        }

        /// <summary>
        /// Opens a PFX with the generated password, first re-protecting one still under the legacy password.
        /// Re-protecting is best effort: when it fails for any reason the legacy password still opens the file,
        /// so a full disk or a locked file never keeps the API from starting.
        /// </summary>
        internal X509Certificate2 OpenPfx(string path, X509KeyStorageFlags flags)
        {
            string? password = null;
            try { password = GetPfxPassword(); }
            catch (Exception ex) { _ = ServiceLogError(ex, "The generated PFX password is unavailable; trying the old one."); }

            if (password != null)
            {
                try { return new X509Certificate2(path, password, flags); }
                catch (CryptographicException) { }
                bool reprotected = false;
                try { reprotected = ReprotectLegacyPfx(path, password); }
                catch (Exception ex) { _ = ServiceLogError(ex, $"{Path.GetFileName(path)} could not be re-protected; it stays under the old password for now."); }
                if (reprotected) return new X509Certificate2(path, password, flags);
            }
            return new X509Certificate2(path, LegacyPfxPassword, flags);
        }

        private bool ReprotectLegacyPfx(string path, string password)
        {
            lock (pfxPasswordGate)
            {
                try
                {
                    // Another caller may have re-protected it while this one waited.
                    using var probe = new X509Certificate2(path, password, X509KeyStorageFlags.EphemeralKeySet);
                    return true;
                }
                catch (CryptographicException) { }

                var certificates = new X509Certificate2Collection();
                try
                {
                    certificates.Import(path, LegacyPfxPassword, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
                }
                catch (CryptographicException)
                {
                    return false;
                }
                try
                {
                    byte[] pfx = certificates.Export(X509ContentType.Pfx, password)
                        ?? throw new CryptographicException("The PFX could not be exported.");
                    WriteFileDurably(path, pfx);
                }
                finally
                {
                    foreach (X509Certificate2 certificate in certificates) certificate.Dispose();
                }
                _ = ServiceLog($"Re-protected {Path.GetFileName(path)} with this machine's generated password (it was under the password in the source code).");
                return true;
            }
        }

        /// <summary>Writes a temp file beside <paramref name="path"/>, flushes it to disk, then swaps it in.</summary>
        private static void WriteFileDurably(string path, byte[] bytes)
        {
            string temp = path + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        private async Task LinkSSLCertificate(string pathToPfx)
        {
            string logDirectory = OmniPaths.GetPath(OmniPaths.GlobalPaths.KlivesCertificateLinkingLogsDirectory);
            string logFilePath = Path.Combine(logDirectory, $"CertificateLinkingLog_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");

            //Delete existing SSL certificate linkage
            string deleteOutput = ExistentialBotUtilities.SendTerminalCommand("netsh", "http delete sslcert hostnameport=klive.dev:443");
            // Log output to a file
            File.AppendAllText(logFilePath, $"[{DateTime.Now}] Delete Output:\n{deleteOutput}\n\n");

            var certificate = OpenPfx(
                pathToPfx,
                X509KeyStorageFlags.MachineKeySet |  // Critical for system-wide access  
                X509KeyStorageFlags.PersistKeySet
            );
            //(serviceManager.GetKliveBotDiscordService()).SendMessageToKlives("Linking Certificate with Thumbprint: " + certificate.Thumbprint);
            using (var store = new X509Store(StoreName.My, StoreLocation.LocalMachine))
            {
                store.Open(OpenFlags.ReadWrite);
                store.Add(certificate); // Install to Local Machine store  
                store.Close();
            }
            string script;
            if (OmniPaths.CheckIfOnServer())
            {
                script = $"http add sslcert hostnameport={domainName}:{apiPORT} certhash={certificate.Thumbprint} appid={{86476d42-f4f3-48f5-9367-ff60f2ed2cdc}} certstorename=MY";
            }
            else
            {
                script = $"http add sslcert ipport=0.0.0.0:{apiPORT} certhash={certificate.Thumbprint} appid={{86476d42-f4f3-48f5-9367-ff60f2ed2cdc}}";
            }
            ServiceLog("Running terminal command: " + script);
            string output = ExistentialBotUtilities.SendTerminalCommand("netsh", script);
            // Log output to a file          
            File.AppendAllText(logFilePath, $"[{DateTime.Now}] Output:\n{output}\n\n");
            DiscordMessageBuilder builder = new DiscordMessageBuilder();
            builder.WithContent("SSL Certificate Linking Output. \n\n Expiration date of certificate: " + certificate.GetExpirationDateString());
            Stream fileStream = File.Open(logFilePath, FileMode.Open);
            builder.AddFile("SSLCertificateLinkingOutput.txt", fileStream);
            //serviceManager.GetKliveBotDiscordService().SendMessageToKlives(builder);
            fileStream.Close();
        }

        // Returns the production TLS certificate (the same PFX used for HTTPS on klive.dev) so
        // other services can reuse it — e.g. KliveMail's inbound SMTP STARTTLS. Returns null if
        // the certificate has not been created yet (caller should fall back to plaintext / retry).
        public X509Certificate2? GetServerCertificate()
        {
            try
            {
                if (certInstaller == null) return null;
                string pfxPath = certInstaller.rootAuthorityPfxPath;
                if (string.IsNullOrEmpty(pfxPath) || !File.Exists(pfxPath)) return null;
                return OpenPfx(
                    pfxPath,
                    X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
            }
            catch (Exception ex)
            {
                ServiceLogError(ex, "Failed to load server certificate for reuse.");
                return null;
            }
        }

        //Example of how to define a route
        //Action<KliveAPI.KliveAPI.UserRequest> lengthyBuffer = async (request) =>
        //  {
        //      //Do work and stuff
        //      await Task.Delay(10000);
        //      //Return a response
        //      await request.ReturnResponse("BLAHAHHH" + RandomGeneration.GenerateRandomLengthOfNumbers(10));
        //  };
        //await serviceManager.GetKliveAPIService().CreateRoute("/omniscience/getmessagecount", getMessageCount);
        public Task CreateRoute(string route, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission)
        {
            ArgumentNullException.ThrowIfNull(permission);
            return CreateRouteCore(route, handler, method, permission, RequestBodyMode.Buffered, DefaultBodyLimit(permission));
        }

        /// <summary>Body limit of a route registered without one, when anyone may call it.</summary>
        internal const long DefaultPublicMaxBodyBytes = 1024 * 1024;
        /// <summary>Body limit of a route registered without one, when the caller must be signed in (above KliveGames' 512 MB uploads).</summary>
        internal const long DefaultMaxBodyBytes = 1024L * 1024 * 1024;

        /// <summary>
        /// CreateRoute used to register no limit at all, so a public POST route buffered whatever an
        /// anonymous caller sent (gigabytes) before its handler could refuse it. A route that needs more
        /// registers through <see cref="CreateBufferedRoute"/> or <see cref="CreateStreamingRoute"/>.
        /// </summary>
        internal static long DefaultBodyLimit(PermissionDef permission)
            => permission.Kind == PermissionKind.Public ? DefaultPublicMaxBodyBytes : DefaultMaxBodyBytes;

        /// <summary>
        /// Creates a conventional buffered route with an enforced request-body limit.
        /// CreateRoute applies <see cref="DefaultBodyLimit"/> instead.
        /// </summary>
        public Task CreateBufferedRoute(string route, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission, long maxBodyBytes)
        {
            return CreateRouteCore(route, handler, method, permission, RequestBodyMode.Buffered, ValidateBodyLimit(maxBodyBytes));
        }

        /// <summary>
        /// Creates a route whose handler consumes UserRequest.RequestBodyStream
        /// directly, without populating userMessageBytes or userMessageContent.
        /// </summary>
        public Task CreateStreamingRoute(string route, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission, long maxBodyBytes)
        {
            return CreateRouteCore(route, handler, method, permission, RequestBodyMode.Streaming, ValidateBodyLimit(maxBodyBytes));
        }

        private Task CreateRouteCore(string route, Func<UserRequest, Task> handler, HttpMethod method, PermissionDef permission, RequestBodyMode requestBodyMode, long? maxBodyBytes)
        {
            ArgumentNullException.ThrowIfNull(handler);
            ArgumentNullException.ThrowIfNull(method);
            // Every route names the permission that gates it; there is no implicit default.
            ArgumentNullException.ThrowIfNull(permission);
            route = NormalizeRoute(route);
            RouteInfo routeInfo = new()
            {
                action = handler,
                permission = permission,
                method = method,
                normalizedMethod = NormalizeMethod(method.Method),
                requestBodyMode = requestBodyMode,
                maxBodyBytes = maxBodyBytes
            };
            string bodyMode = requestBodyMode == RequestBodyMode.Streaming ? "streaming" : "buffered";
            string limit = maxBodyBytes.HasValue ? $", max body {maxBodyBytes.Value} bytes" : string.Empty;
            if (ControllerLookup.TryAdd(route, routeInfo))
            {
                ServiceLog($"New {routeInfo.normalizedMethod} route created: {route} ({bodyMode}{limit})");
                return Task.CompletedTask;
            }
            if (!ControllerLookup.TryGetValue(route, out RouteInfo first)) return Task.CompletedTask;
            if (first.normalizedMethod != routeInfo.normalizedMethod)
            {
                string key = MethodRouteKey(routeInfo.normalizedMethod, route);
                if (AdditionalMethodRoutes.TryAdd(key, routeInfo))
                {
                    ServiceLog($"New {routeInfo.normalizedMethod} route created: {route} ({bodyMode}{limit}; shares its path with {first.normalizedMethod})");
                    return Task.CompletedTask;
                }
                AdditionalMethodRoutes.TryGetValue(key, out first);
            }
            // The same path and method again. A restarting service re-registers the same handler,
            // which is expected; a different handler is a collision, and the first one keeps
            // answering. Say so, because otherwise the second handler simply never runs.
            if (first.action != null && !SameHandler(first.action, handler))
            {
                string message = $"Route collision: {routeInfo.normalizedMethod} {route} is already registered by another handler, so this registration was ignored.";
                routeCollisions.Enqueue(message);
                ServiceLogError(message);
            }
            return Task.CompletedTask;
        }

        private readonly ConcurrentQueue<string> routeCollisions = new();
        /// <summary>Registrations ignored because another handler already owned the path and method.</summary>
        internal IReadOnlyCollection<string> RouteCollisions => routeCollisions;

        /// <summary>
        /// Whether two handlers are the same code, whatever closure instance carries them — so a service
        /// registering its routes again is not mistaken for a collision. Wrappers (a try/catch guard, a
        /// permission shim) share one method across every route, so the delegates they captured count too.
        /// </summary>
        private static bool SameHandler(Delegate a, Delegate b)
        {
            if (a.Method != b.Method) return false;
            var inner = (Delegate d) => d.Target == null || !Attribute.IsDefined(d.Target.GetType(), typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute))
                ? Array.Empty<MethodInfo>()
                : d.Target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                    .Select(f => f.GetValue(d.Target) as Delegate).Where(x => x != null).Select(x => x!.Method).ToArray();
            return inner(a).SequenceEqual(inner(b));
        }

        private static string MethodRouteKey(string method, string route)
        {
            string m = NormalizeMethod(method);
            return (m == "HEAD" ? "GET" : m) + " " + route;
        }

        /// <summary>The handler for this request's method on a path: the path's first registration,
        /// or the one registered for this method alongside it.</summary>
        private RouteInfo ResolveMethodRoute(string route, RouteInfo first, string requestMethod)
            => !IsRequestMethodAllowed(requestMethod, first.normalizedMethod)
               && AdditionalMethodRoutes.TryGetValue(MethodRouteKey(requestMethod, route), out RouteInfo byMethod)
                ? byMethod : first;

        /// <summary>Every method a path answers, for the Allow header of a 405.</summary>
        private string AllowedMethodsFor(string route, RouteInfo first)
        {
            var methods = new List<string> { first.normalizedMethod };
            foreach (var (key, info) in AdditionalMethodRoutes)
                if (string.Equals(PathOfMethodRouteKey(key), route, StringComparison.OrdinalIgnoreCase))
                    methods.Add(info.normalizedMethod);
            return string.Join(", ", methods.Distinct(StringComparer.OrdinalIgnoreCase));
        }

        private static string PathOfMethodRouteKey(string key)
        {
            int space = key.IndexOf(' ');
            return space < 0 ? key : key[(space + 1)..];
        }

        private static long ValidateBodyLimit(long maxBodyBytes)
        {
            if (maxBodyBytes < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxBodyBytes), "The maximum request body size cannot be negative.");
            }
            return maxBodyBytes;
        }

        public Task CreateWebSocketRoute(string route, Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfileManager.KMProfile?, Task> handler, PermissionDef permission)
            => CreateWebSocketRouteCore(route, handler, permission, null);

        /// <summary>
        /// A <see cref="Perms.Public"/> WebSocket route whose handler also admits signed-in profiles holding
        /// <paramref name="profilePermission"/>. The upgrade is not gated by it, but a socket opened with a
        /// profile that holds it is closed once the profile no longer does (see <see cref="WatchSocketAccess"/>).
        /// </summary>
        public Task CreateWebSocketRoute(string route, Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfileManager.KMProfile?, Task> handler, PermissionDef permission, PermissionDef profilePermission)
        {
            ArgumentNullException.ThrowIfNull(profilePermission);
            return CreateWebSocketRouteCore(route, handler, permission, profilePermission);
        }

        private async Task CreateWebSocketRouteCore(string route, Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfileManager.KMProfile?, Task> handler, PermissionDef permission, PermissionDef? profilePermission)
        {
            ArgumentNullException.ThrowIfNull(permission);
            route = NormalizeRoute(route);
            var info = new WebSocketRouteInfo
            {
                handler = handler,
                permission = permission,
                profilePermission = profilePermission,
                agentAuth = false
            };
            if (WebSocketRouteLookup.TryAdd(route, info))
            {
                ServiceLog($"New WebSocket route created: {route}");
            }
        }

        /// <summary>
        /// A WebSocket route for machine agents. The agent token is validated inside the
        /// handler, not by the browser profile/session evaluator.
        /// </summary>
        public async Task CreateAgentWebSocketRoute(string route, Func<HttpListenerContext, WebSocket, NameValueCollection, KMProfileManager.KMProfile?, Task> handler)
        {
            route = NormalizeRoute(route);
            var info = new WebSocketRouteInfo
            {
                handler = handler,
                permission = Perms.Public,
                agentAuth = true
            };
            if (WebSocketRouteLookup.TryAdd(route, info))
            {
                ServiceLog($"New agent WebSocket route created: {route}");
            }
        }

        private static string NormalizeRoute(string route)
        {
            if (string.IsNullOrWhiteSpace(route))
            {
                return "/";
            }

            int queryStart = route.IndexOf('?');
            if (queryStart >= 0)
            {
                route = route[..queryStart];
            }

            route = route.Trim();
            if (!route.StartsWith('/'))
            {
                route = "/" + route;
            }

            if (route.Length > 1)
            {
                route = route.TrimEnd('/');
            }

            return route;
        }

        private static string NormalizeMethod(string method)
        {
            return (method ?? string.Empty).Trim().ToUpperInvariant();
        }

        /// <summary>Routes outside OmniGlobalSettings whose request bodies carry a secret (registered by their module).</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SecretBodyRoutes = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Treats a route like the settings routes: its request body (a password, a session cookie) is never stored by
        /// OmniDefence, its headers and user agent are not captured, errors are logged without the URL's details, and the
        /// response is no-store. Every other POST body is kept (up to 64 KB, secret fields masked by
        /// <see cref="RedactRequestBodyForAudit"/>) in OmniDefence's request log.
        /// </summary>
        public static void MarkSecretBodyRoute(string route) => SecretBodyRoutes[NormalizeRoute(route)] = 0;

        internal static bool IsSensitiveSettingsRoute(string? route)
        {
            const string prefix = "/OmniGlobalSettings";
            if (string.IsNullOrWhiteSpace(route)) return false;
            string normalized = NormalizeRoute(route);
            return normalized.Equals(prefix, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)
                || SecretBodyRoutes.ContainsKey(normalized);
        }

        private static void ApplySensitiveSettingsResponseHeaders(NameValueCollection headers)
        {
            headers.Set("Cache-Control", "no-store, private");
            headers.Set("Pragma", "no-cache");
            headers.Set("Expires", "0");
            headers.Set("X-Content-Type-Options", "nosniff");
            headers.Set("Referrer-Policy", "no-referrer");
            headers.Set("Strict-Transport-Security", "max-age=31536000");
            headers.Remove("ETag");
        }

        internal static void RedactSensitiveSettingsRequestAudit(RequestRow row)
        {
            if (!ShouldRedactSensitiveSettingsAudit(row.Route, row.BodyText)) return;
            // Do not retain secret JSON, password-verification hashes, or untrusted
            // header/query values alongside an otherwise encrypted settings file.
            row.Query = null;
            row.BodyText = null;
            row.BodyHash = null;
            row.BodyLength = 0;
            row.BodyTruncated = false;
            row.HeadersJson = null;
            row.UserAgent = null;
            row.ClientPage = null;
        }

        internal static bool ShouldRedactSensitiveSettingsAudit(string? route, string? bodyText)
        {
            if (IsSensitiveSettingsRoute(route)) return true;
            if (!NormalizeRoute(route ?? "").Equals("/batch", StringComparison.OrdinalIgnoreCase)) return false;
            // Truncated or malformed bodies cannot prove that no secret-setting
            // path was present. Redact those conservatively, including old audits.
            if (string.IsNullOrWhiteSpace(bodyText)) return true;
            try
            {
                using var reader = new JsonTextReader(new StringReader(bodyText)) { MaxDepth = 32 };
                JToken token = JToken.Load(reader);
                if (token is not JArray) return true;
                IEnumerable<JToken> values = ((JContainer)token).DescendantsAndSelf();
                return values.Any(value => value.Type == JTokenType.String && IsSensitiveSettingsRoute(value.Value<string>()));
            }
            catch (JsonException) { return true; }
        }

        private static bool CanRequestCarryBody(string method)
        {
            var normalizedMethod = NormalizeMethod(method);
            return normalizedMethod == "POST" || normalizedMethod == "PUT" || normalizedMethod == "PATCH";
        }

        private static bool IsRequestMethodAllowed(string requestMethod, string routeMethod)
        {
            string normalizedRequestMethod = NormalizeMethod(requestMethod);
            string normalizedRouteMethod = NormalizeMethod(routeMethod);
            return normalizedRequestMethod == normalizedRouteMethod
                || (normalizedRequestMethod == "HEAD" && normalizedRouteMethod == "GET");
        }


        private static bool IsWebsiteClientRequest(HttpListenerRequest req)
        {
            string client = req.Headers["X-Klive-Client"] ?? string.Empty;
            if (string.Equals(client, "website", StringComparison.OrdinalIgnoreCase)) return true;
            if (!string.IsNullOrWhiteSpace(req.Headers["X-Klive-Page"])) return true;

            // Only the website's own origins count. Any non-empty Origin or Referer used to, so a
            // guesser adding "Referer: x" was scored as a website visitor.
            return IsKnownSiteUrl(req.Headers["Origin"]) || IsKnownSiteUrl(req.Headers["Referer"]);
        }

        /// <summary>The Klives Management website's host; the API itself is <see cref="domainName"/>.</summary>
        internal const string WebsiteDomainName = "klive.uk";

        /// <summary>An absolute http(s) URL on the website, the API, a subdomain of either, or this machine.</summary>
        internal static bool IsKnownSiteUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
            string host = uri.IdnHost.TrimEnd('.');
            foreach (string site in new[] { WebsiteDomainName, domainName })
            {
                if (host.Equals(site, StringComparison.OrdinalIgnoreCase)
                    || host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return uri.IsLoopback;
        }

        /// <summary>
        /// Where /redirect may send a browser: a path on this site, or an https address on the website
        /// or the API. Anything else (another site, a script URL, a protocol-relative "//host") is refused.
        /// </summary>
        internal static string? SafeRedirectTarget(string? requested)
        {
            if (string.IsNullOrWhiteSpace(requested)) return null;
            string target = requested.Trim();
            if (target.Length > 2048 || target.Any(char.IsControl)) return null;
            if (target.StartsWith('/'))
            {
                return target.StartsWith("//", StringComparison.Ordinal) || target.StartsWith("/\\", StringComparison.Ordinal) ? null : target;
            }
            if (!Uri.TryCreate(target, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps || uri.IsLoopback) return null;
            if (!string.IsNullOrEmpty(uri.UserInfo) || !IsKnownSiteUrl(target)) return null;
            return uri.AbsoluteUri;
        }

        /// <summary>
        /// Plain HTTP (port <see cref="apiHTTPPORT"/>) is for this machine and the local network. From
        /// anywhere else only /ping is answered, so a password or session token sent to http:// is never
        /// accepted from the internet. <see cref="allowPlainHttpFromInternet"/> turns the check off.
        /// </summary>
        internal static bool IsPlainHttpAllowed(IPAddress? remote, string route, bool allowFromInternet)
        {
            if (allowFromInternet || string.Equals(route, "/ping", StringComparison.OrdinalIgnoreCase)) return true;
            return remote != null && IsLocalNetworkAddress(remote);
        }

        internal static bool IsLocalNetworkAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                return b[0] == 10
                    || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 169 && b[1] == 254);
            }
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
            {
                byte first = address.GetAddressBytes()[0];
                return address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || (first & 0xFE) == 0xFC;
            }
            return false;
        }

        // Names (letters and digits only, lower case) whose values are secrets wherever they appear.
        private static readonly string[] SecretNameFragments =
        {
            "password", "passwd", "passphrase", "secret", "apikey", "privatekey", "accesskey", "signingkey",
            "clientkey", "consumerkey", "sessionkey", "credential", "authorization", "cookie", "bearer",
        };

        /// <summary>
        /// Whether a JSON property, form field or query parameter carries a secret. Names ending in
        /// "token" count (token, accessToken, oauth_token); counts such as maxTokens do not. In a query
        /// string "key", "code" and "sig" count too (API keys, OAuth codes, signed links).
        /// </summary>
        internal static bool IsSecretFieldName(string? name, bool queryParameter = false)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var sb = new StringBuilder(name.Length);
            foreach (char c in name) if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            string n = sb.ToString();
            if (n.Length == 0) return false;
            if (n.EndsWith("token", StringComparison.Ordinal)) return true;
            if (n is "pin" or "otp" or "totp") return true;
            if (queryParameter && n is "key" or "code" or "sig" or "signature") return true;
            foreach (string fragment in SecretNameFragments)
                if (n.Contains(fragment, StringComparison.Ordinal)) return true;
            return false;
        }

        internal const string RedactedValue = "[REDACTED]";

        /// <summary>
        /// A query string with the values of secret parameters (?authorization=kms_…, ?token=…) masked,
        /// for OmniDefence's request log and the error log. Everything else is kept as sent.
        /// </summary>
        internal static string? RedactQueryForAudit(string? query)
        {
            if (string.IsNullOrEmpty(query)) return query;
            bool leading = query[0] == '?';
            string[] parts = (leading ? query[1..] : query).Split('&');
            bool changed = false;
            for (int i = 0; i < parts.Length; i++)
            {
                int eq = parts[i].IndexOf('=');
                string rawName = eq < 0 ? parts[i] : parts[i][..eq];
                string name;
                try { name = Uri.UnescapeDataString(rawName.Replace('+', ' ')); } catch { name = rawName; }
                if (eq < 0 || eq == parts[i].Length - 1 || !IsSecretFieldName(name, queryParameter: true)) continue;
                parts[i] = rawName + "=" + RedactedValue;
                changed = true;
            }
            if (!changed) return query;
            return (leading ? "?" : "") + string.Join("&", parts);
        }

        /// <summary>A URL (a Referer, a page address) with its secret query values masked.</summary>
        internal static string? RedactUrlForAudit(string? url)
        {
            if (string.IsNullOrEmpty(url)) return url;
            int q = url.IndexOf('?');
            if (q < 0) return url;
            int hash = url.IndexOf('#', q);
            string query = hash < 0 ? url[q..] : url[q..hash];
            return url[..q] + RedactQueryForAudit(query) + (hash < 0 ? "" : url[hash..]);
        }

        /// <summary>The request's path and query, secrets masked, for a log line. The raw URL can carry a session token.</summary>
        internal static string UrlForLog(HttpListenerRequest? req)
        {
            try
            {
                if (req == null) return "(no request)";
                string path = req.Url?.AbsolutePath ?? "/";
                return path + (RedactQueryForAudit(req.Url?.Query) ?? "");
            }
            catch { return "(unreadable url)"; }
        }

        /// <summary>
        /// Routes whose body carries a credential in a form the field names cannot reveal (a bare JSON
        /// string, a "value" or "key" field). Their bodies are never kept, nor hashed, in OmniDefence's request log.
        /// </summary>
        private static readonly HashSet<string> CredentialBodyRoutes = new(StringComparer.OrdinalIgnoreCase)
        {
            "/KMProfiles/Login", "/KMProfiles/AttemptLogin", "/KMProfiles/password/change", "/KMProfiles/credentials/reset",
            "/klivellm/routers/key",
            // Retired in October 2026, listed for the rows it left: its body was the new password as raw text.
            "/KMProfiles/ChangeProfilePassword",
        };

        // Words that mark text which could not be parsed as holding a secret somewhere.
        private static readonly string[] SecretTextMarkers =
        {
            "password", "passwd", "secret", "token", "apikey", "api_key", "private_key", "authorization", "cookie", "credential",
        };

        /// <summary>
        /// The request body as OmniDefence may keep it. A login, a password change or any body with a
        /// secret field (password, appSecret, token…) used to be stored verbatim. JSON and form bodies
        /// keep their shape with secret values masked; a credential route's body, and text that cannot
        /// be parsed but mentions a secret, is dropped. <c>Redacted</c> means the body's hash must not
        /// be kept either, since a hash of a short password is easily reversed.
        /// </summary>
        internal static (string? Text, bool Redacted) RedactRequestBodyForAudit(string? route, string? bodyText, string? contentType)
        {
            if (string.IsNullOrEmpty(bodyText)) return (bodyText, false);
            if (!string.IsNullOrEmpty(route) && CredentialBodyRoutes.Contains(NormalizeRoute(route))) return (null, true);

            string trimmed = bodyText.TrimStart();
            if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
            {
                try
                {
                    using var reader = new JsonTextReader(new StringReader(bodyText))
                    {
                        MaxDepth = 64,
                        DateParseHandling = DateParseHandling.None,
                        FloatParseHandling = FloatParseHandling.Decimal,
                    };
                    if (JToken.Load(reader) is not JContainer token) return (bodyText, false);
                    var secrets = token.DescendantsAndSelf().OfType<JProperty>()
                        .Where(p => IsSecretFieldName(p.Name) && p.Value.Type != JTokenType.Null).ToList();
                    if (secrets.Count == 0) return (bodyText, false);
                    foreach (JProperty p in secrets) p.Value = RedactedValue;
                    return (token.ToString(Formatting.None), true);
                }
                catch (JsonException) { /* truncated or malformed: judged as plain text below */ }
            }
            else if (contentType?.Contains("x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase) == true)
            {
                string? masked = RedactQueryForAudit(bodyText);
                return ReferenceEquals(masked, bodyText) ? (bodyText, false) : (masked, true);
            }

            foreach (string marker in SecretTextMarkers)
                if (bodyText.Contains(marker, StringComparison.OrdinalIgnoreCase)) return (null, true);
            return (bodyText, false);
        }

        /// <summary>A credential that is not a session token, i.e. a password sent as the bearer.</summary>
        internal static bool IsPasswordCredential(string? credential)
        {
            string? normalized = Omnipotent.Profiles.Credentials.ProfileCredentials.NormalizeCredential(credential);
            return normalized != null && !Omnipotent.Profiles.Credentials.ProfileCredentials.IsSessionToken(normalized);
        }

        private static string RetryAfterSeconds(TimeSpan wait) => Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString();

        /// <summary>How often a password refused by the throttle is written to the sign-in log, per address.</summary>
        private readonly KMProfileManager.AttemptLimiter throttledAuthEvents = new(1, TimeSpan.FromMinutes(1));

        /// <summary>How often an open socket's credential and permission are checked again.</summary>
        internal static readonly TimeSpan SocketAccessRecheckInterval = TimeSpan.FromSeconds(15);

        /// <summary>
        /// Keeps an accepted WebSocket's access live. Access used to be decided once at the upgrade, so
        /// a socket kept its authority after "sign out everywhere", a suspension, a deleted profile or a
        /// removed grant until its holder hung up. The credential is resolved again every
        /// <see cref="SocketAccessRecheckInterval"/> (at once when its session is revoked) and the socket
        /// is aborted as soon as <see cref="WatchedSocketPermission"/> no longer passes. Dispose when the handler ends.
        /// </summary>
        private IDisposable? WatchSocketAccess(WebSocket socket, string? credential, string ip, WebSocketRouteInfo routeInfo,
            KMProfileManager.KMProfile? user, Omnipotent.Profiles.Sessions.KMSession? session, string route)
        {
            var manager = profileManager;
            PermissionDef? permission = WatchedSocketPermission(routeInfo, user, route);
            if (manager == null || permission == null || string.IsNullOrWhiteSpace(credential)) return null;

            var stop = new CancellationTokenSource();
            var wake = new SemaphoreSlim(0, 1);
            var store = manager.Sessions;
            Action<Omnipotent.Profiles.Sessions.KMSession>? onRevoked = null;
            if (session != null && store != null)
            {
                string sessionId = session.SessionId;
                onRevoked = revoked =>
                {
                    if (revoked?.SessionId != sessionId) return;
                    try { wake.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
                };
                store.Revoked += onRevoked;
            }

            _ = Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested && socket.State is WebSocketState.Open or WebSocketState.CloseSent or WebSocketState.CloseReceived)
                    {
                        try { await wake.WaitAsync(SocketAccessRecheckInterval, stop.Token); }
                        catch (OperationCanceledException) { return; }
                        if (stop.IsCancellationRequested) return;

                        var auth = (profileManager ?? manager).Authenticate(credential, ip, touch: false);
                        AccessDenyReason ended = SocketAccessEnded(auth.Profile, permission, auth.Failure);
                        if (ended == AccessDenyReason.None) continue;

                        _ = ServiceLog($"Closed the WebSocket on {route}: its access ended ({ended}).");
                        try { socket.Abort(); } catch { }
                        return;
                    }
                }
                catch (Exception ex)
                {
                    _ = ServiceLogError(ex, $"WebSocket access check failed on {route}.");
                }
            });

            return new SocketAccessWatch(() =>
            {
                try { stop.Cancel(); } catch { }
                if (onRevoked != null) store!.Revoked -= onRevoked;
            });
        }

        /// <summary>Public socket routes that follow their caller's session themselves and must say why it ended before closing.</summary>
        private static readonly HashSet<string> SelfWatchedSocketRoutes = new(StringComparer.OrdinalIgnoreCase) { "/KMProfiles/SessionWatch" };

        /// <summary>
        /// The permission an open socket must keep passing, or null when it is not watched. A Public socket
        /// is watched only when it was opened with a profile: a handoff token, a hub or a chat guest has none.
        /// It keeps the route's profile permission if the profile held it (otherwise something else let it in),
        /// and in any case a credential that is still good.
        /// </summary>
        internal static PermissionDef? WatchedSocketPermission(WebSocketRouteInfo routeInfo, KMProfileManager.KMProfile? user, string route)
        {
            if (routeInfo.permission.Kind != PermissionKind.Public) return routeInfo.permission;
            if (user == null || SelfWatchedSocketRoutes.Contains(route)) return null;
            return routeInfo.profilePermission != null && AccessEvaluator.Can(user, routeInfo.profilePermission)
                ? routeInfo.profilePermission
                : routeInfo.permission;
        }

        /// <summary>Why a watched socket must close now, or None. For Public: the credential, the login or a suspension.</summary>
        internal static AccessDenyReason SocketAccessEnded(KMProfileManager.KMProfile? profile, PermissionDef permission, AccessDenyReason credentialFailure)
        {
            if (permission.Kind != PermissionKind.Public) return AccessEvaluator.Evaluate(profile, permission, credentialFailure).Reason;
            AccessDenyReason signedIn = AccessEvaluator.Evaluate(profile, Perms.SignedIn, credentialFailure).Reason;
            if (signedIn != AccessDenyReason.None) return signedIn;
            return !profile!.IsOwner && profile.IsSuspended(DateTime.UtcNow) ? AccessDenyReason.Suspended : AccessDenyReason.None;
        }

        private sealed class SocketAccessWatch : IDisposable
        {
            private Action? onDispose;
            public SocketAccessWatch(Action onDispose) => this.onDispose = onDispose;
            public void Dispose() => Interlocked.Exchange(ref onDispose, null)?.Invoke();
        }

        /// <summary>
        /// Resolves a session token or password to its profile (and session). In memory and O(1);
        /// never waits on I/O. Before the profile manager has loaded, every credential is invalid.
        /// <paramref name="retryAfter"/> is set when a password was refused unchecked, because too many
        /// wrong ones came from this address.
        /// </summary>
        private KMProfileManager.AuthResult ResolveCredential(string credential, string? ip, out TimeSpan? retryAfter)
        {
            retryAfter = null;
            var manager = profileManager;
            if (manager == null) return new KMProfileManager.AuthResult(null, null, AccessDenyReason.InvalidCredential, null);
            return manager.AuthenticateCaller(credential, ip, out retryAfter);
        }

        private static readonly HashSet<string> SensitiveHeaderNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "Authorization", "Cookie", "Set-Cookie", "Proxy-Authorization"
        };

        /// <summary>The request headers as OmniDefence keeps them: credentials, and any header named like one (X-Steward-Hook-Token, X-Api-Key), masked.</summary>
        internal static string? CaptureHeadersJson(NameValueCollection? headers)
        {
            try
            {
                if (headers == null || headers.Count == 0) return null;
                var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string? key in headers.AllKeys)
                {
                    if (string.IsNullOrEmpty(key)) continue;
                    string raw = headers[key] ?? string.Empty;
                    if (SensitiveHeaderNames.Contains(key) || IsSecretFieldName(key))
                    {
                        dict[key] = string.IsNullOrEmpty(raw) ? "[empty]" : "[REDACTED:" + raw.Length + "]";
                    }
                    else
                    {
                        if (key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || key.Equals("X-Klive-Page", StringComparison.OrdinalIgnoreCase))
                            raw = RedactUrlForAudit(raw) ?? string.Empty;
                        if (raw.Length > 4096) raw = raw.Substring(0, 4096) + "...[truncated]";
                        dict[key] = raw;
                    }
                }
                string json = JsonConvert.SerializeObject(dict);
                if (json.Length > 32768) json = json.Substring(0, 32768);
                return json;
            }
            catch { return null; }
        }

        private static (string? text, bool truncated) TruncateBodyForStorage(byte[]? bodyBytes, string? bodyText, int maxBytes)
        {
            if (bodyBytes == null || bodyBytes.Length == 0) return (null, false);
            if (bodyBytes.Length <= maxBytes) return (bodyText ?? string.Empty, false);
            string truncated = Encoding.UTF8.GetString(bodyBytes, 0, maxBytes);
            return (truncated, true);
        }

        internal sealed class RequestBodyTooLargeException : IOException
        {
            public long MaxBodyBytes { get; }

            public RequestBodyTooLargeException(long maxBodyBytes)
                : base($"Request body exceeds the route limit of {maxBodyBytes} bytes.")
            {
                MaxBodyBytes = maxBodyBytes;
            }
        }

        /// <summary>
        /// The client hung up while its request body was still being read. That is the caller's
        /// doing, not a server fault, so it is recorded as a 499 rather than an error-logged 500.
        /// </summary>
        internal sealed class RequestBodyAbortedException : IOException
        {
            public RequestBodyAbortedException(Exception inner)
                : base("The client disconnected while sending the request body.", inner) { }
        }

        /// <summary>
        /// Read-only wrapper that keeps the HttpListener request stream unread until
        /// the route handler consumes it, while enforcing the route limit and hashing
        /// the bytes that are successfully delivered to the handler.
        /// </summary>
        internal sealed class AuditedRequestBodyStream : Stream
        {
            private readonly Stream inner;
            private readonly long? maxBodyBytes;
            private readonly long declaredLength;
            private readonly RequestBodyAuditState audit;
            private readonly IncrementalHash hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            private long bytesRead;
            private bool sawEndOfStream;
            private bool finished;

            public AuditedRequestBodyStream(Stream inner, long? maxBodyBytes, long declaredLength, RequestBodyAuditState audit)
            {
                this.inner = inner ?? throw new ArgumentNullException(nameof(inner));
                this.maxBodyBytes = maxBodyBytes;
                this.declaredLength = declaredLength;
                this.audit = audit ?? throw new ArgumentNullException(nameof(audit));
            }

            public override bool CanRead => !finished && inner.CanRead;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position
            {
                get => bytesRead;
                set => throw new NotSupportedException();
            }

            public override void Flush() { }
            public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override int Read(byte[] buffer, int offset, int count)
            {
                EnsureReadable();
                ArgumentNullException.ThrowIfNull(buffer);
                if ((uint)offset > buffer.Length || (uint)count > buffer.Length - offset)
                    throw new ArgumentOutOfRangeException();
                if (count == 0) return 0;
                if (IsAtLimit) return ProbeForOverflow();
                int allowedCount = GetAllowedReadCount(count);
                int read = inner.Read(buffer, offset, allowedCount);
                return ProcessRead(buffer.AsSpan(offset, read));
            }

            public override int Read(Span<byte> buffer)
            {
                EnsureReadable();
                if (buffer.IsEmpty) return 0;
                if (IsAtLimit) return ProbeForOverflow();
                int allowedCount = GetAllowedReadCount(buffer.Length);
                int read = inner.Read(buffer[..allowedCount]);
                return ProcessRead(buffer[..read]);
            }

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                EnsureReadable();
                ArgumentNullException.ThrowIfNull(buffer);
                if ((uint)offset > buffer.Length || (uint)count > buffer.Length - offset)
                    throw new ArgumentOutOfRangeException();
                if (count == 0) return 0;
                if (IsAtLimit) return await ProbeForOverflowAsync(cancellationToken);
                int allowedCount = GetAllowedReadCount(count);
                int read = await inner.ReadAsync(buffer, offset, allowedCount, cancellationToken);
                return ProcessRead(buffer.AsSpan(offset, read));
            }

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                EnsureReadable();
                if (buffer.IsEmpty) return 0;
                if (IsAtLimit) return await ProbeForOverflowAsync(cancellationToken);
                int allowedCount = GetAllowedReadCount(buffer.Length);
                int read = await inner.ReadAsync(buffer[..allowedCount], cancellationToken);
                return ProcessRead(buffer.Span[..read]);
            }

            public override int ReadByte()
            {
                Span<byte> oneByte = stackalloc byte[1];
                return Read(oneByte) == 0 ? -1 : oneByte[0];
            }

            private bool IsAtLimit => maxBodyBytes.HasValue && bytesRead == maxBodyBytes.Value;

            public bool CompleteBody => sawEndOfStream || (declaredLength >= 0 && bytesRead == declaredLength);

            private void EnsureReadable()
            {
                if (finished) throw new ObjectDisposedException(nameof(AuditedRequestBodyStream));
            }

            private int GetAllowedReadCount(int requestedCount)
            {
                if (requestedCount <= 0) return 0;
                if (!maxBodyBytes.HasValue) return requestedCount;

                long remaining = maxBodyBytes.Value - bytesRead;
                if (remaining < 0) throw new RequestBodyTooLargeException(maxBodyBytes.Value);
                return (int)Math.Min(requestedCount, Math.Min((long)int.MaxValue, remaining));
            }

            private int ProbeForOverflow()
            {
                if (declaredLength >= 0 && declaredLength == bytesRead)
                {
                    sawEndOfStream = true;
                    Finish();
                    return 0;
                }

                int extraByte = inner.ReadByte();
                if (extraByte < 0)
                {
                    sawEndOfStream = true;
                    Finish();
                    return 0;
                }

                audit.ReportOversized(bytesRead == long.MaxValue ? long.MaxValue : bytesRead + 1);
                throw new RequestBodyTooLargeException(maxBodyBytes!.Value);
            }

            private async ValueTask<int> ProbeForOverflowAsync(CancellationToken cancellationToken)
            {
                if (declaredLength >= 0 && declaredLength == bytesRead)
                {
                    sawEndOfStream = true;
                    Finish();
                    return 0;
                }

                byte[] probe = new byte[1];
                int read = await inner.ReadAsync(probe.AsMemory(), cancellationToken);
                if (read == 0)
                {
                    sawEndOfStream = true;
                    Finish();
                    return 0;
                }

                audit.ReportOversized(bytesRead == long.MaxValue ? long.MaxValue : bytesRead + 1);
                throw new RequestBodyTooLargeException(maxBodyBytes!.Value);
            }

            private int ProcessRead(ReadOnlySpan<byte> data)
            {
                if (data.Length == 0)
                {
                    sawEndOfStream = true;
                    Finish();
                    return 0;
                }

                long newLength = checked(bytesRead + data.Length);
                if (maxBodyBytes.HasValue && newLength > maxBodyBytes.Value)
                {
                    audit.ReportOversized(newLength);
                    throw new RequestBodyTooLargeException(maxBodyBytes.Value);
                }

                hasher.AppendData(data);
                bytesRead = newLength;
                return data.Length;
            }

            public void Finish()
            {
                if (finished) return;
                finished = true;

                // With a known Content-Length, reading exactly that many bytes is a
                // complete body even if the handler did not perform one final EOF read.
                bool completeBody = CompleteBody;
                if (completeBody)
                {
                    string hash = bytesRead == 0 ? string.Empty : Convert.ToHexString(hasher.GetHashAndReset());
                    audit.ReportAutomatically(bytesRead, hash);
                }
                else
                {
                    // A handler may intentionally inspect only a prefix. Record what was
                    // actually observed, but never claim a hash for an incomplete entity.
                    audit.ReportAutomatically(bytesRead, null);
                }
                hasher.Dispose();
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing) Finish();
                // HttpListener owns the underlying request stream.
                base.Dispose(disposing);
            }
        }

        private async Task<(byte[] BodyBytes, string BodyText)> ReadRequestBodyAsync(HttpListenerRequest req, long? maxBodyBytes = null)
        {
            if (!req.HasEntityBody || !CanRequestCarryBody(req.HttpMethod))
            {
                return (Array.Empty<byte>(), string.Empty);
            }

            if (maxBodyBytes.HasValue && req.ContentLength64 > maxBodyBytes.Value)
            {
                throw new RequestBodyTooLargeException(maxBodyBytes.Value);
            }

            // Grow with the bytes that actually arrive. Sizing the buffer from the caller's
            // Content-Length committed up to 2 GB per request before a byte was read.
            int bodyCapacity = req.ContentLength64 > 0
                ? (int)Math.Min(req.ContentLength64, InitialBodyBufferBytes)
                : 0;

            using MemoryStream bodyStream = bodyCapacity > 0 ? new MemoryStream(bodyCapacity) : new MemoryStream();
            byte[] buffer = new byte[81920];
            long totalRead = 0;
            while (true)
            {
                int requested = buffer.Length;
                if (maxBodyBytes.HasValue)
                {
                    long remaining = maxBodyBytes.Value - totalRead;
                    long detectionWindow = remaining == long.MaxValue ? long.MaxValue : remaining + 1;
                    requested = (int)Math.Min(buffer.Length, detectionWindow);
                }

                int read;
                try
                {
                    read = await req.InputStream.ReadAsync(buffer.AsMemory(0, requested));
                }
                catch (Exception ex) when (ex is HttpListenerException or IOException
                                               or ObjectDisposedException or System.Net.Sockets.SocketException)
                {
                    throw new RequestBodyAbortedException(ex);
                }
                if (read == 0) break;

                totalRead = checked(totalRead + read);
                if (maxBodyBytes.HasValue && totalRead > maxBodyBytes.Value)
                {
                    throw new RequestBodyTooLargeException(maxBodyBytes.Value);
                }
                await bodyStream.WriteAsync(buffer.AsMemory(0, read));
            }
            byte[] bodyBytes = bodyStream.ToArray();
            string bodyText = bodyBytes.Length == 0
                ? string.Empty
                : Encoding.UTF8.GetString(bodyBytes);

            return (bodyBytes, bodyText);
        }

        private const int InitialBodyBufferBytes = 1024 * 1024;

        /// <summary>
        /// Reads at most <paramref name="maxBytes"/> of a body that is only wanted for the audit (a POST
        /// to no route). <c>Complete</c> is false when more was sent; the rest is left unread, so the
        /// caller must not keep the connection alive. The whole body used to be read into a buffer
        /// sized from the caller's Content-Length, which let anyone commit gigabytes per request.
        /// </summary>
        internal static async Task<(byte[] Prefix, bool Complete)> ReadRequestBodyPrefixAsync(Stream input, int maxBytes)
        {
            using var prefix = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            while (prefix.Length <= maxBytes)
            {
                int want = (int)Math.Min(buffer.Length, maxBytes + 1 - prefix.Length);
                int read = await input.ReadAsync(buffer.AsMemory(0, want));
                if (read == 0) return (prefix.ToArray(), true);
                prefix.Write(buffer, 0, read);
            }
            byte[] all = prefix.ToArray();
            return (all.AsSpan(0, maxBytes).ToArray(), false);
        }

        /// <summary>
        /// Launches several concurrent accept loops over the single shared
        /// <see cref="HttpListener"/> (which fully supports simultaneous
        /// <c>GetContextAsync</c> calls). A single accept loop is both a throughput
        /// ceiling — only one request can be dequeued from http.sys at a time — and a
        /// fragility: if that one loop's thread is momentarily busy, nothing is accepted.
        /// Running N loops removes both. Actual request work never runs on an accept
        /// thread (see <see cref="ServerListenLoop"/>), so this is purely about how fast
        /// contexts are pulled off the http.sys queue.
        /// </summary>
        private void StartServerListenLoops()
        {
            int loopCount = Math.Max(4, Environment.ProcessorCount);
            ServiceLog($"Starting {loopCount} concurrent HTTP accept loops.");
            for (int i = 0; i < loopCount; i++)
            {
                ServerListenLoop();
            }
        }

        private async void ServerListenLoop()
        {
            while (ContinueListenLoop)
            {
                try
                {
                    HttpListenerContext context = await listener.GetContextAsync();
                    // Stopwatch stamp of the accept: the telemetry DispatchQueue stage is
                    // the gap from here to a pool thread actually starting the request.
                    long acceptTimestamp = Stopwatch.GetTimestamp();
                    Interlocked.Increment(ref _acceptsTotal);
                    // Timestamp every accept: a stale value while pings fail means the
                    // listen loop is wedged (not dequeuing from http.sys) rather than a
                    // slow handler downstream.
                    Interlocked.Exchange(ref _lastContextAcceptedUtcTicks, DateTime.UtcNow.Ticks);
                    // Hand the request off to the thread pool rather than running it here.
                    // ProcessRequestAsync is async, but an async method executes
                    // SYNCHRONOUSLY on the calling thread until its first *suspending*
                    // await — and this pipeline's whole prologue (auth = in-memory dict,
                    // OmniDefence gate, cache lookup) plus any handler's synchronous or
                    // blocking prologue complete before that first suspension. Running it
                    // inline would therefore execute that work on THIS accept thread,
                    // blocking GetContextAsync — and thus acceptance of EVERY other
                    // request — until it yields. Task.Run moves it to a pool thread (128
                    // min), so a slow/blocking handler can never stall global acceptance.
                    // Mirrors the /batch handler's existing use of Task.Run for the same
                    // reason ("handlers with synchronous prologues don't serialise each other").
                    _ = Task.Run(() => ProcessRequestAsync(context, acceptTimestamp));
                }
                catch (Exception ioe)
                {
                    if (ContinueListenLoop)
                    {
                        _ = ServiceLogError(ioe, "Error in ServerListenLoop");
                        await Task.Delay(1000); // Prevent tight spin if listener completely breaks
                    }
                }
            }
        }

        private OmniDefenceService? _defenceCache;
        /// <summary>
        /// The defence gate fails open. A fault inside OmniDefence costs protection for that request,
        /// never the request itself: a throwing gate used to answer every request on the server,
        /// /ping included, with a 500 until OmniDefence recovered.
        /// </summary>
        private IpThreatTracker.GateDecision EvaluateDefenceGate(OmniDefenceService defence, string ip, string route)
        {
            try
            {
                return defence.EvaluateRequestGate(ip, route);
            }
            catch (Exception ex)
            {
                long now = Environment.TickCount64;
                long last = Interlocked.Read(ref _lastGateFaultLogTicks);
                if (now - last >= 60_000 && Interlocked.CompareExchange(ref _lastGateFaultLogTicks, now, last) == last)
                    _ = ServiceLogError(ex, "OmniDefence request gate failed; requests are let through until it recovers.");
                return IpThreatTracker.GateDecision.Allow;
            }
        }

        private OmniDefenceService? TryGetDefence()
        {
            if (_defenceCache != null && _defenceCache.IsServiceActive()) return _defenceCache;
            try
            {
                _defenceCache = GetActiveServices().OfType<OmniDefenceService>().FirstOrDefault();
                return _defenceCache;
            }
            catch { return null; }
        }

        /// <summary>
        /// Periodically refreshes the response-cache configuration from OmniSettings
        /// (registering them so they appear in the settings UI). A 15s cadence gives
        /// a near-instant kill switch without hooking the settings-changed event,
        /// mirroring how the watchdog reads its own setting each loop.
        /// </summary>
        private async void StartResponseCacheConfigWatcher()
        {
            while (ContinueListenLoop)
            {
                throttledAuthEvents.Sweep(DateTime.UtcNow);
                try
                {
                    // The cache is ON by default and the setting is a kill switch. It is
                    // deliberately named ...Disabled (not the old ...Enabled): OmniSettings
                    // persist their default on first read, so live servers already have
                    // KliveAPIResponseCacheEnabled=false materialized from the initial
                    // default-off rollout — flipping that default in code would never
                    // take effect on them. A fresh inverted setting defaults every
                    // deployment to cached-on while keeping a one-toggle escape hatch.
                    bool disabled = await GetBoolOmniSetting("KliveAPIResponseCacheDisabled", defaultValue: false);
                    int maxMB = await GetIntOmniSetting("KliveAPICacheMaxMB", defaultValue: 256);
                    string denylist = await GetStringOmniSetting("KliveAPICacheDenylistPrefixes", defaultValue: "") ?? "";

                    cacheEnabled = !disabled;
                    cacheDenylistPrefixes = ParseDenylist(denylist);
                    allowPlainHttpFromInternet = await ReadAllowPlainHttpFromInternetAsync();
                    responseCache.Configure((long)Math.Max(1, maxMB) * 1024 * 1024, 10_000);

                    // Telemetry kill switches are inverted (…Disabled) for the same reason.
                    telemetryOptions.Disabled = await GetBoolOmniSetting("KliveAPITelemetryDisabled", defaultValue: false);
                    telemetryOptions.RumDisabled = await GetBoolOmniSetting("KliveAPITelemetryRumDisabled", defaultValue: false);
                    telemetryOptions.SlowTraceMs = Math.Max(10, await GetIntOmniSetting("KliveAPITelemetrySlowTraceMs", defaultValue: 1000));
                    telemetryOptions.SamplesPerRouteMinute = Math.Clamp(await GetIntOmniSetting("KliveAPITelemetryTraceSamplesPerRouteMinute", defaultValue: 2), 0, 60);
                    telemetryOptions.ApdexTargetMs = Math.Max(1, await GetIntOmniSetting("KliveAPITelemetryApdexTargetMs", defaultValue: 250));
                    telemetryOptions.Retention1mDays = Math.Clamp(await GetIntOmniSetting("KliveAPITelemetryRetention1mDays", defaultValue: 14), 1, 90);
                    telemetryOptions.Retention1hDays = Math.Clamp(await GetIntOmniSetting("KliveAPITelemetryRetention1hDays", defaultValue: 400), 8, 3650);
                    telemetryOptions.TraceRetentionDays = Math.Clamp(await GetIntOmniSetting("KliveAPITelemetryTraceRetentionDays", defaultValue: 7), 1, 90);
                }
                catch { /* settings manager may not be ready yet; retry next loop */ }

                try { await Task.Delay(15000, cancellationToken.Token); }
                catch (TaskCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
            }
        }

        /// <summary>The setting itself. KAPIReachabilityMonitor asks too: port 5000 is only forwarded while it is on.</summary>
        internal Task<bool> ReadAllowPlainHttpFromInternetAsync() => GetBoolOmniSetting("KliveAPIAllowPlainHttpFromInternet", defaultValue: false);

        private static string[] ParseDenylist(string csv)
        {
            if (string.IsNullOrWhiteSpace(csv)) return Array.Empty<string>();
            return csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.ToLowerInvariant())
                .Where(s => s.Length > 0)
                .ToArray();
        }

        private bool IsRouteDenylisted(string route)
        {
            string[] list = cacheDenylistPrefixes;
            if (list.Length == 0) return false;
            string r = route.ToLowerInvariant();
            foreach (string prefix in list)
            {
                if (r.StartsWith(prefix, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool ClientRequestedNoCache(HttpListenerRequest req)
        {
            string? cc = req.Headers["Cache-Control"];
            return !string.IsNullOrEmpty(cc) && cc.Contains("no-cache", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// The single dispatch chokepoint for the response cache. On a cache-eligible
        /// GET it serves a valid stored entry (near-free, incl. 304s), otherwise it
        /// runs the handler exactly as before while teeing the response and tracking
        /// the datasets it read, then stores the result if the fill is cacheable.
        /// Non-GET, disabled, denylisted, or forced-bypass requests run untouched.
        /// </summary>
        private async Task DispatchRouteAsync(RouteInfo routeData, UserRequest request, string route)
        {
            RequestTrace? trace = request.trace;
            if (!cacheEnabled
                || IsSensitiveSettingsRoute(route)
                || NormalizeMethod(request.req.HttpMethod) != "GET"
                || IsRouteDenylisted(route))
            {
                trace?.Enter(TelemetryStage.Handler);
                await routeData.action(request);
                return;
            }

            trace?.Enter(TelemetryStage.CacheLookup);

            string? userId = request.user?.UserID;
            string key = ResponseCache.BuildKey(route, request.userParameters, userId, request.req.Headers["Range"]);

            bool forceBypass = request.user?.IsOwner == true && ClientRequestedNoCache(request.req);

            if (!forceBypass)
            {
                CacheEntry? hit = responseCache.TryGetValid(key);
                if (hit != null)
                {
                    responseCache.RecordHit(route);
                    if (trace != null) trace.Cache = TelemetryCacheStatus.Hit;
                    await CachedResponseWriter.WriteCachedResponseAsync(request.context, request.req, hit, request.requestTimer, trace);
                    return;
                }
            }

            // Miss (or forced bypass): fill while recording + tracking dependencies.
            if (forceBypass) responseCache.RecordBypass(route);
            else responseCache.RecordMiss(route);
            if (trace != null) trace.Cache = forceBypass ? TelemetryCacheStatus.Bypass : TelemetryCacheStatus.Miss;
            try { request.context.Response.Headers.Set("X-KliveAPI-Cache", forceBypass ? "BYPASS" : "MISS"); } catch { }

            var recording = new ResponseRecording();
            request.recording = recording;
            DependencyScope scope = CacheDeps.OpenScope();
            trace?.Enter(TelemetryStage.Handler);
            try
            {
                await routeData.action(request);
            }
            finally
            {
                CacheDeps.Seal(scope);
            }

            try { responseCache.TryStoreFromRecording(key, recording, scope); }
            catch { /* storing must never affect the already-sent response */ }
        }

        private async Task ProcessRequestAsync(HttpListenerContext context, long acceptTimestamp = 0)
        {
            Stopwatch requestStopwatch = Stopwatch.StartNew();
            int inFlightNow = Interlocked.Increment(ref _inFlightRequests);
            // Trace starts at the accept instant; everything until now was DispatchQueue.
            RequestTrace? trace = telemetry != null && !telemetryOptions.Disabled
                ? new RequestTrace(acceptTimestamp != 0 ? acceptTimestamp : Stopwatch.GetTimestamp())
                : null;
            if (trace != null)
            {
                trace.Enter(TelemetryStage.Prologue);
                trace.InFlightAtStart = inFlightNow;
                RequestTrace.Current = trace;
            }
            bool matchedRoute = false;
            bool shouldRecordStatistics = true;
            bool sensitiveSettingsRequest = false;
            string statsRoute = context?.Request?.Url?.AbsolutePath ?? context?.Request?.RawUrl ?? "/";
            string statsMethod = NormalizeMethod(context?.Request?.HttpMethod ?? string.Empty);

            // OmniDefence telemetry locals (captured into finally)
            string defenceIp = "";
            string? defenceUserAgent = null;
            string? defenceQueryString = null;
            string? defenceBodyHash = null;
            long defenceBodyLength = 0;
            string? defencePermKey = null;
            // Per-profile activity (profile console); captured into the finally block.
            KMProfileManager.KMProfile? activityProfile = null;
            Omnipotent.Profiles.Sessions.KMSession? activitySession = null;
            PermissionDef? activityPermission = null;
            string? defenceProfileId = null;
            string? defenceProfileName = null;
            int? defenceProfileRank = null;
            string? defenceDenyReason = null;
            string defenceRequestOrigin = "DirectApi";
            string? defenceClientPage = null;
            bool defenceFromWebsite = false;
            RequestOutcome defenceOutcome = RequestOutcome.Success;
            bool defenceSkipRecord = false;
            string? defenceBodyText = null;
            bool defenceBodyTruncated = false;
            string? defenceHeadersJson = null;
            RequestSignals? defenceSignals = null;
            RequestBodyAuditState? defenceBodyAudit = null;
            AuditedRequestBodyStream? streamingBodyStream = null;
            byte[]? sensitiveRequestBodyBytes = null;
            const int MaxStoredBodyBytes = 65536; // 64KB cap for stored body text

            try
            {
                HttpListenerRequest req = context.Request;
                string query = req.Url?.Query ?? string.Empty;
                string route = NormalizeRoute(req.Url?.AbsolutePath ?? req.RawUrl);
                sensitiveSettingsRequest = IsSensitiveSettingsRoute(route);
                statsRoute = route;
                statsMethod = NormalizeMethod(req.HttpMethod);
                defenceIp = OmniDefenceService.ExtractClientIp(req);
                defenceUserAgent = sensitiveSettingsRequest ? null : req.UserAgent;
                // A WebSocket upgrade carries its session token as ?authorization=, a webhook as ?token=.
                defenceQueryString = sensitiveSettingsRequest ? null : RedactQueryForAudit(query);
                defenceFromWebsite = IsWebsiteClientRequest(req);
                defenceClientPage = sensitiveSettingsRequest ? null : RedactUrlForAudit(req.Headers["X-Klive-Page"] ?? req.Headers["Referer"]);
                defenceHeadersJson = sensitiveSettingsRequest ? null : CaptureHeadersJson(req.Headers);
                // Headers are copied now, while the request is live; the outcome is filled in the finally.
                defenceSignals = sensitiveSettingsRequest ? null : RequestSignals.Capture(req, defenceIp);
                string defenceAuthHeader = req.Headers["Authorization"] ?? string.Empty;
                defenceRequestOrigin = defenceFromWebsite ? (string.IsNullOrWhiteSpace(defenceAuthHeader) ? "WebsiteNoProfile" : "WebsiteInvalidProfile") : "DirectApi";
                NameValueCollection nameValueCollection = string.IsNullOrEmpty(query)
                    ? new NameValueCollection()
                    : HttpUtility.ParseQueryString(query);
                UserRequest request = new();
                request.req = req;
                request.route = route;
                request.context = context;
                request.ParentService = this;
                request.requestTimer = requestStopwatch;
                request.trace = trace;
                request.userParameters = nameValueCollection;
                request.user = null;
                request.userMessageBytes = Array.Empty<byte>();
                request.userMessageContent = string.Empty;

                if (req.IsSecureConnection)
                {
                    context.Response.Headers.Set("Strict-Transport-Security", "max-age=31536000");
                }
                else if (!IsPlainHttpAllowed(req.RemoteEndPoint?.Address, route, allowPlainHttpFromInternet))
                {
                    // Refused before any credential is looked at or any body is read.
                    defenceOutcome = RequestOutcome.ClientError;
                    defenceDenyReason = "HTTPSRequired";
                    context.Response.KeepAlive = false;
                    await request.ReturnResponse(JsonConvert.SerializeObject(new { error = "HTTPSRequired", message = $"Use https://{domainName}." }),
                        "application/json", new NameValueCollection { { "Cache-Control", "no-store" } }, HttpStatusCode.Forbidden);
                    return;
                }

                if (sensitiveSettingsRequest)
                {
                    ApplySensitiveSettingsResponseHeaders(context.Response.Headers);
                    // HTTP is also exposed for health checks. Never accept settings
                    // credentials or bodies on it, and never trust client-provided
                    // X-Forwarded-Proto as evidence of an encrypted connection.
                    if (!req.IsSecureConnection)
                    {
                        defenceOutcome = RequestOutcome.ClientError;
                        defenceDenyReason = "HTTPSRequired";
                        context.Response.KeepAlive = false;
                        await request.ReturnResponse("HTTPSRequired", code: HttpStatusCode.Forbidden);
                        return;
                    }
                }

                //HANDLE PREFLIGHT REQUESTS
                if (NormalizeMethod(request.req.HttpMethod) == "OPTIONS")
                {
                    shouldRecordStatistics = false;
                    defenceSkipRecord = true;
                    // Preflights are real client latency but not API work: one pseudo-series.
                    if (trace != null) trace.SeriesOverride = ApiTelemetry.PreflightSeries;
                    await request.ReturnResponse("", "text/plain", null, HttpStatusCode.OK);
                    return;
                }

                // Credentials are resolved once, up front. Browsers cannot set headers on a
                // WebSocket, so an upgrade may carry the token as ?authorization= instead. Only a session
                // token: a password there is never looked at, and refused below.
                KMProfileManager.KMProfile? preResolvedUser = null;
                Omnipotent.Profiles.Sessions.KMSession? preResolvedSession = null;
                AccessDenyReason credentialFailure = AccessDenyReason.NoCredential;
                string originWithoutProfile = defenceRequestOrigin;
                string? credential = string.IsNullOrWhiteSpace(defenceAuthHeader) ? null : defenceAuthHeader;
                string? socketUrlCredential = req.IsWebSocketRequest ? nameValueCollection["authorization"] : null;
                bool passwordInSocketUrl = IsPasswordCredential(socketUrlCredential);
                if (credential == null && !passwordInSocketUrl) credential = socketUrlCredential;
                // An agent's own token is not a password, and must not count as a wrong one.
                if (req.IsWebSocketRequest && IsPasswordCredential(credential)
                    && WebSocketRouteLookup.TryGetValue(route, out WebSocketRouteInfo socketRoute) && socketRoute.agentAuth) credential = null;
                TimeSpan? credentialRetryAfter = null;
                if (!string.IsNullOrWhiteSpace(credential))
                {
                    trace?.Enter(TelemetryStage.Auth);
                    var auth = ResolveCredential(credential, defenceIp, out credentialRetryAfter);
                    trace?.Enter(TelemetryStage.Prologue);
                    preResolvedUser = auth.Profile;
                    preResolvedSession = auth.Session;
                    credentialFailure = auth.Failure;
                    if (preResolvedUser != null)
                    {
                        defenceProfileId = preResolvedUser.UserID;
                        defenceProfileName = preResolvedUser.Name;
                        defenceProfileRank = (int)preResolvedUser.Rank;
                        defenceRequestOrigin = defenceFromWebsite ? "WebsiteProfile" : "DirectApiProfile";
                        activityProfile = preResolvedUser;
                        activitySession = preResolvedSession;
                    }
                }
                // Only an owner session (unguessable) passes a blocked IP. An owner password used as
                // the bearer did too, so a blocked guesser still learned which guess was right.
                bool skipDefenceGateForOwner = preResolvedUser?.IsOwner == true && preResolvedSession != null;
                // Profiles load a moment after the listener starts (longer on the first boot that
                // migrates passwords). Until then a credential can't be checked: say "try again",
                // never "signed out", so a restart doesn't log the website out.
                bool authNotReady = credential != null && preResolvedUser == null && profileManager?.IsLoaded != true;

                // ---- OmniDefence pre-dispatch gate ----
                var defence = TryGetDefence();
                if (defence != null && !string.IsNullOrEmpty(defenceIp) && !skipDefenceGateForOwner)
                {
                    trace?.Enter(TelemetryStage.DefenceGate);
                    var decision = EvaluateDefenceGate(defence, defenceIp, route);
                    trace?.Enter(TelemetryStage.Prologue);
                    if (decision != IpThreatTracker.GateDecision.Allow && trace != null) trace.Denied = true;
                    if (decision != IpThreatTracker.GateDecision.Allow && preResolvedSession == null)
                    {
                        // Recorded as a wrong guess is: a row naming the owner would link this IP to
                        // him, and the gate lets every request from a linked IP through.
                        defenceProfileId = null;
                        defenceProfileName = null;
                        defenceProfileRank = null;
                        defenceRequestOrigin = originWithoutProfile;
                        activityProfile = null;
                    }
                    if (decision == IpThreatTracker.GateDecision.Block)
                    {
                        defenceOutcome = RequestOutcome.PreBlocked;
                        defenceDenyReason = "IPBlocked";
                        context.Response.StatusCode = (int)HttpStatusCode.Forbidden;
                        context.Response.Close();
                        return;
                    }
                    else if (decision == IpThreatTracker.GateDecision.Tarpit)
                    {
                        trace?.Enter(TelemetryStage.DefenceDelay);
                        try { await Task.Delay(TimeSpan.FromSeconds(15) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 5000)), cancellationToken.Token); } catch { }
                        trace?.Enter(TelemetryStage.Prologue);
                        defenceDenyReason = "Tarpit";
                        defenceOutcome = RequestOutcome.PreBlocked;
                        context.Response.StatusCode = (int)HttpStatusCode.ServiceUnavailable;
                        context.Response.Close();
                        return;
                    }
                    else if (decision == IpThreatTracker.GateDecision.Honeypot)
                    {
                        defenceDenyReason = "Honeypot";
                        // A trap route is the IP's own doing; a Honeypot-status IP is served junk on
                        // every route. Either way it is not a Success, which used to lower the score.
                        defenceOutcome = defence.IsHoneypotRoute(route) ? RequestOutcome.HoneypotHit : RequestOutcome.PreBlocked;
                        string junk = defence.GenerateHoneypotResponse(defenceIp);
                        await request.ReturnResponse(junk, "application/json");
                        return;
                    }
                }

                // Records, scores and (for repeat offenders) slows down a caller that no profile answers for.
                async Task NoteUnauthenticatedAsync(PermissionDef needed, AccessDenyReason reason, string? used, bool notChecked = false)
                {
                    if (credentialRetryAfter != null && !notChecked)
                    {
                        // Refused by the throttle, so it may well be the right password from a device that
                        // polls: scored as a guess, that turned a wait of minutes into a blocked address.
                        // The guesses that were looked at have been scored.
                        defenceOutcome = RequestOutcome.ClientError;
                        defenceDenyReason = "TooManyAttempts";
                        // Nothing ends a stream of these, so the sign-in log gets one a minute; the request log has them all.
                        if (defence != null && throttledAuthEvents.TryTake(IpThreatTracker.NetworkKey(defenceIp), DateTime.UtcNow) == null)
                        {
                            _ = defence.RecordAuthEventAsync(new AuthEventRow
                            {
                                UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                                Ip = defenceIp,
                                Type = "TooManyAttempts",
                                Route = route,
                                UserAgent = defenceUserAgent,
                                Detail = "Requires " + needed.Key + "; password refused unchecked"
                            });
                        }
                        return;
                    }
                    _ = ServiceLog($"Route {route} was requested without valid credentials.", false);
                    // A wrong password is a guess wherever it claims to come from: the website headers
                    // are set by the client, and used to cut its score from InvalidPassword to WebsiteNoProfile.
                    // One that was never looked at told the caller nothing.
                    bool isWebsiteNoProfile = defenceFromWebsite && (notChecked || !IsPasswordCredential(used));
                    defenceOutcome = isWebsiteNoProfile ? RequestOutcome.WebsiteNoProfile : RequestOutcome.UnauthRoute;
                    defenceDenyReason = isWebsiteNoProfile
                        ? (string.IsNullOrWhiteSpace(used) ? "WebsiteNoProfile" : "WebsiteInvalidProfile")
                        : "NoProfile";
                    if (defence != null)
                    {
                        _ = defence.RecordAuthEventAsync(new AuthEventRow
                        {
                            UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            Ip = defenceIp,
                            Type = isWebsiteNoProfile
                                ? defenceDenyReason
                                : string.IsNullOrWhiteSpace(used) ? "UnauthRoute" : "InvalidPassword",
                            Route = route,
                            UserAgent = defenceUserAgent,
                            Detail = "Requires " + needed.Key + (reason is AccessDenyReason.SessionRevoked or AccessDenyReason.SessionExpired ? "; " + reason : "")
                                + (notChecked ? "; password in a WebSocket URL, refused unchecked" : "")
                                + (string.IsNullOrWhiteSpace(defenceClientPage) ? "" : "; Page " + defenceClientPage)
                        });
                        if (!isWebsiteNoProfile && !string.IsNullOrWhiteSpace(used))
                        {
                            defenceOutcome = RequestOutcome.InvalidPassword;
                            defenceDenyReason = "InvalidPassword";
                        }
                    }
                    if (isWebsiteNoProfile || req.IsWebSocketRequest)
                    {
                        // Smart tarpit: the first few failures per IP fail fast so a
                        // legitimate user with a stale cookie gets an instant logout
                        // redirect instead of 6-9s hangs; repeat offenders (scanners)
                        // still get the escalating delay. If OmniDefence is down we
                        // fail fast rather than slow.
                        const int FastFailAuthFailures = 3;
                        int recentFailures = defence?.RegisterAuthFailure(defenceIp) ?? 0;
                        if (recentFailures > FastFailAuthFailures)
                        {
                            trace?.Enter(TelemetryStage.DefenceDelay);
                            try { await Task.Delay(TimeSpan.FromSeconds(6) + TimeSpan.FromMilliseconds(Random.Shared.Next(0, 3000)), cancellationToken.Token); } catch { }
                            trace?.Enter(TelemetryStage.Prologue);
                        }
                    }
                }

                // --- WebSocket upgrade handling ---
                if (req.IsWebSocketRequest && WebSocketRouteLookup.TryGetValue(route, out WebSocketRouteInfo wsRouteData))
                {
                    shouldRecordStatistics = false;
                    defenceSkipRecord = true;
                    activityProfile = null; // a socket is one long connection, not a request
                    trace = null; // long-lived sockets would only distort request latency
                    request.trace = null;
                    RequestTrace.Current = null;
                    request.user = preResolvedUser;
                    request.session = preResolvedSession;
                    request.permission = wsRouteData.permission;

                    // A refused credential is recorded and scored as on any other route; an accepted
                    // socket is not a request.
                    async Task NoteSocketCredentialAsync(string? used, bool notChecked = false)
                    {
                        defenceSkipRecord = false;
                        matchedRoute = true;
                        defencePermKey = wsRouteData.permission.Key;
                        defenceRequestOrigin = defenceFromWebsite ? "WebsiteInvalidProfile" : "DirectApi";
                        await NoteUnauthenticatedAsync(wsRouteData.permission, credentialFailure, used, notChecked);
                    }
                    async Task RefuseSocketCredentialAsync(string? used, bool notChecked = false)
                    {
                        await NoteSocketCredentialAsync(used, notChecked);
                        if (!notChecked && credentialRetryAfter is TimeSpan wait)
                        {
                            context.Response.StatusCode = (int)HttpStatusCode.TooManyRequests;
                            context.Response.Headers.Set("Retry-After", RetryAfterSeconds(wait));
                        }
                        else context.Response.StatusCode = (int)HttpStatusCode.Unauthorized;
                        context.Response.Close();
                    }

                    // Accepted from the URL, a password made every socket route a place to test guesses:
                    // 101 for a right one, 401 for a wrong one. The handlers of Public routes read the URL
                    // themselves, so this comes before the permission. Agent sockets put their own token
                    // there, and SessionWatch turns a password away itself, telling the tab to come back.
                    if (passwordInSocketUrl && !wsRouteData.agentAuth && !SelfWatchedSocketRoutes.Contains(route))
                    {
                        await RefuseSocketCredentialAsync(socketUrlCredential, notChecked: true);
                        return;
                    }

                    // A wrong password in the header, before the permission for the same reason: a Public
                    // route would open, unrecorded, and its handler treats a right one differently.
                    if (preResolvedUser == null && !authNotReady && IsPasswordCredential(credential))
                    {
                        if (!SelfWatchedSocketRoutes.Contains(route))
                        {
                            await RefuseSocketCredentialAsync(credential);
                            return;
                        }
                        await NoteSocketCredentialAsync(credential);
                    }

                    // Agent-token sockets authenticate inside the handler; they do not have a
                    // browser profile. Everything else goes through the normal access evaluator.
                    if (wsRouteData.agentAuth)
                    {
                        var agentContext = await context.AcceptWebSocketAsync(subProtocol: null);
                        await wsRouteData.handler(context, agentContext.WebSocket, nameValueCollection, preResolvedUser);
                        return;
                    }

                    // Same decision as HTTP routes - including CanLogin, suspension and read-only,
                    // which the old rank gate never checked for sockets.
                    var wsDecision = AccessEvaluator.Evaluate(preResolvedUser, wsRouteData.permission, credentialFailure);
                    if (wsDecision.Allowed)
                    {
                        var wsContext = await context.AcceptWebSocketAsync(subProtocol: null);
                        using var accessWatch = WatchSocketAccess(wsContext.WebSocket, credential, defenceIp, wsRouteData, preResolvedUser, preResolvedSession, route);
                        await wsRouteData.handler(context, wsContext.WebSocket, nameValueCollection, preResolvedUser);
                    }
                    else if (preResolvedUser == null && credential != null && !authNotReady)
                    {
                        await RefuseSocketCredentialAsync(credential);
                    }
                    else
                    {
                        context.Response.StatusCode = authNotReady ? 503 : wsDecision.IsAuthenticationFailure ? 401 : 403;
                        context.Response.Close();
                    }
                    return;
                }

                if (ControllerLookup.TryGetValue(route, out RouteInfo firstRoute))
                {
                    RouteInfo routeData = ResolveMethodRoute(route, firstRoute, req.HttpMethod);
                    if (sensitiveSettingsRequest)
                        routeData.maxBodyBytes = Math.Min(routeData.maxBodyBytes ?? 1024 * 1024, 1024 * 1024);
                    matchedRoute = true;
                    defencePermKey = routeData.permission.Key;
                    activityPermission = routeData.permission;
                    if (!IsRequestMethodAllowed(req.HttpMethod, routeData.normalizedMethod))
                    {
                        defenceOutcome = RequestOutcome.IncorrectMethod;
                        defenceDenyReason = "IncorrectHTTPMethod";
                        await DenyMethodAsync(request, AllowedMethodsFor(route, firstRoute));
                        return;
                    }

                    if (routeData.requestBodyMode == RequestBodyMode.Streaming)
                    {
                        long declaredBodyLength = req.ContentLength64 >= 0 ? req.ContentLength64 : 0;
                        // Streaming audit records bytes actually observed, not an untrusted
                        // Content-Length declaration. A known oversize is reported explicitly.
                        defenceBodyAudit = new RequestBodyAuditState(0);
                        streamingBodyStream = new AuditedRequestBodyStream(
                            req.InputStream,
                            routeData.maxBodyBytes,
                            req.ContentLength64,
                            defenceBodyAudit);
                        request.requestBodyAudit = defenceBodyAudit;
                        request.streamingRequestBody = streamingBodyStream;
                        defenceBodyLength = 0;
                    }

                    request.user = preResolvedUser;
                    request.session = preResolvedSession;
                    request.permission = routeData.permission;

                    if (defenceFromWebsite)
                    {
                        defenceRequestOrigin = request.user != null
                            ? "WebsiteProfile"
                            : routeData.permission.Kind == PermissionKind.Public
                                ? "WebsitePublicNoProfile"
                                : string.IsNullOrWhiteSpace(credential)
                                    ? "WebsiteNoProfile"
                                    : "WebsiteInvalidProfile";
                    }
                    else
                    {
                        defenceRequestOrigin = request.user != null ? "DirectApiProfile" : "DirectApi";
                    }

                    async Task PrepareBodyForDispatchAsync()
                    {
                        // Do not reveal a private route's body limit until its permission check
                        // has passed. Unknown/chunked lengths are enforced while reading.
                        if (routeData.maxBodyBytes.HasValue && req.HasEntityBody &&
                            req.ContentLength64 > routeData.maxBodyBytes.Value)
                        {
                            defenceBodyLength = req.ContentLength64;
                            defenceBodyAudit?.ReportOversized(req.ContentLength64);
                            throw new RequestBodyTooLargeException(routeData.maxBodyBytes.Value);
                        }
                        if (routeData.requestBodyMode == RequestBodyMode.Buffered && CanRequestCarryBody(req.HttpMethod))
                        {
                            trace?.Enter(TelemetryStage.RequestBodyRead);
                            (request.userMessageBytes, request.userMessageContent) = await ReadRequestBodyAsync(req, routeData.maxBodyBytes);
                            if (sensitiveSettingsRequest) sensitiveRequestBodyBytes = request.userMessageBytes;
                            trace?.Enter(TelemetryStage.Prologue);
                            defenceBodyLength = request.userMessageBytes?.LongLength ?? 0;
                            if (!sensitiveSettingsRequest)
                            {
                                defenceBodyHash = OmniDefenceService.HashBody(request.userMessageBytes ?? Array.Empty<byte>());
                                (defenceBodyText, defenceBodyTruncated) = TruncateBodyForStorage(
                                    request.userMessageBytes, request.userMessageContent, MaxStoredBodyBytes);
                                (defenceBodyText, bool redacted) = RedactRequestBodyForAudit(route, defenceBodyText, req.ContentType);
                                if (redacted) defenceBodyHash = null;
                            }
                        }
                    }

                    var access = AccessEvaluator.Evaluate(request.user, routeData.permission, credentialFailure);
                    if (access.Allowed)
                    {
                        await PrepareBodyForDispatchAsync();
                        await DispatchRouteAsync(routeData, request, route);
                        return;
                    }

                    defenceDenyReason = access.Reason.ToString();
                    if (authNotReady)
                    {
                        defenceOutcome = RequestOutcome.ClientError;
                        defenceDenyReason = "AuthNotReady";
                        var retryHeaders = new NameValueCollection { { "Retry-After", "2" }, { "Cache-Control", "no-store" } };
                        await request.ReturnResponse(JsonConvert.SerializeObject(new { error = "Starting", message = "Klives Management is starting up. Try again in a moment." }),
                            "application/json", retryHeaders, HttpStatusCode.ServiceUnavailable);
                        return;
                    }
                    if (request.user != null)
                    {
                        // Signed in but not allowed (missing permission, suspended, read-only or
                        // login turned off). Answered with the JSON contract, never a redirect.
                        defenceOutcome = RequestOutcome.InsufficientClearance;
                        if (defence != null)
                        {
                            _ = defence.RecordAuthEventAsync(new AuthEventRow
                            {
                                UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                                Ip = defenceIp,
                                Type = access.Reason == AccessDenyReason.MissingPermission ? "InsufficientClearance" : access.Reason.ToString(),
                                ProfileId = request.user.UserID,
                                ProfileName = request.user.Name,
                                Route = route,
                                UserAgent = defenceUserAgent,
                                Detail = "Requires " + routeData.permission.Key
                            });
                        }
                        await DenyAccessAsync(request, access, route);
                        return;
                    }

                    await NoteUnauthenticatedAsync(routeData.permission, access.Reason, credential);
                    if (credentialRetryAfter is TimeSpan wait)
                    {
                        var throttledHeaders = new NameValueCollection
                        {
                            { "Retry-After", RetryAfterSeconds(wait) },
                            { "Cache-Control", "no-store" }
                        };
                        await request.ReturnResponse(JsonConvert.SerializeObject(new { error = "TooManyAttempts", message = "Too many wrong passwords from this address. Sign in for a session token, or wait and try again." }),
                            "application/json", throttledHeaders, HttpStatusCode.TooManyRequests);
                        return;
                    }
                    await DenyAccessAsync(request, access, route);
                }
                else
                {
                    defenceOutcome = RequestOutcome.NotFound;
                    if (!sensitiveSettingsRequest && CanRequestCarryBody(req.HttpMethod) && req.HasEntityBody)
                    {
                        try
                        {
                            var (bodyBytes, complete) = await ReadRequestBodyPrefixAsync(req.InputStream, MaxStoredBodyBytes);
                            defenceBodyLength = complete ? bodyBytes.LongLength : Math.Max(bodyBytes.LongLength, req.ContentLength64);
                            defenceBodyTruncated = !complete;
                            // A hash of a prefix would claim a body it never saw.
                            if (complete) defenceBodyHash = OmniDefenceService.HashBody(bodyBytes);
                            if (!complete) context.Response.KeepAlive = false;
                            string text = Encoding.UTF8.GetString(bodyBytes);
                            (defenceBodyText, bool redacted) = RedactRequestBodyForAudit(route, text, req.ContentType);
                            if (redacted) defenceBodyHash = null;
                        }
                        catch
                        {
                            try { context.Response.KeepAlive = false; } catch { }
                        }
                    }
                    if (sensitiveSettingsRequest && req.HasEntityBody) context.Response.KeepAlive = false;
                    await request.ReturnResponse("Route not found", "text/plain", null, HttpStatusCode.NotFound);
                }
            }
            catch (RequestBodyTooLargeException ex)
            {
                defenceDenyReason = "RequestBodyTooLarge";
                defenceOutcome = RequestOutcome.ClientError;
                try { context.Response.KeepAlive = false; } catch { }
                await ReturnPayloadTooLargeAsync(context, ex.MaxBodyBytes);
            }
            catch (RequestBodyAbortedException ex)
            {
                // Nothing can be written back to a caller that has gone. 499 ("client closed
                // request") keeps these out of the server-error rate and the error log.
                if (trace != null) trace.ClientDisconnected = true;
                defenceOutcome = RequestOutcome.ClientError;
                try { context.Response.StatusCode = 499; } catch { }
                try { context.Response.Abort(); } catch { }
                _ = ServiceLog($"Client disconnected while sending the request body for {statsMethod} {statsRoute} ({ex.InnerException?.GetType().Name}).", false);
            }
            catch (Exception ex)
            {
                if (trace != null) trace.Exception = true;
                // The caller gets an id to quote; the exception (paths, SQL, file layout) stays in the log.
                string errorId = trace?.TraceIdHex ?? Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
                if (sensitiveSettingsRequest)
                    _ = ServiceLogError($"Error processing request: {statsRoute} ({ex.GetType().Name}) [error {errorId}]");
                else
                    _ = ServiceLogError(ex, $"Error processing request: {UrlForLog(context?.Request)} [error {errorId}]");
                defenceOutcome = RequestOutcome.ServerError;
                try
                {
                    if (context?.Response != null && context.Response.OutputStream.CanWrite)
                    {
                        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
                        context.Response.ContentType = "application/json";
                        byte[] errorBytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                        {
                            Error = "Unhandled exception while processing request.",
                            Route = statsRoute,
                            Message = sensitiveSettingsRequest ? "Sensitive settings request failed." : "Something went wrong on the server. Quote error " + errorId + " when reporting it.",
                            ErrorId = errorId
                        }));
                        context.Response.ContentLength64 = errorBytes.Length;
                        await context.Response.OutputStream.WriteAsync(errorBytes, 0, errorBytes.Length);
                        context.Response.Close();
                    }
                }
                catch
                {
                }
            }
            finally
            {
                if (sensitiveRequestBodyBytes != null) CryptographicOperations.ZeroMemory(sensitiveRequestBodyBytes);
                trace?.Enter(TelemetryStage.Teardown);
                Interlocked.Decrement(ref _inFlightRequests);
                Interlocked.Exchange(ref _lastRequestCompletedUtcTicks, DateTime.UtcNow.Ticks);

                // Surface any request that itself ran slowly (as opposed to the process
                // being globally starved). If /ping timeouts coincide with these, a real
                // handler is hogging the pipeline; if they don't, the stall is elsewhere.
                try
                {
                    double elapsedMs = requestStopwatch.Elapsed.TotalMilliseconds;
                    if (elapsedMs >= SlowRequestLogThresholdMs)
                    {
                        int statusForLog = context?.Response?.StatusCode ?? 0;
                        _ = ServiceLog($"[watchdog-diag] Slow request: {statsMethod} {statsRoute} " +
                            $"took {elapsedMs:F0}ms (status {statusForLog}). {CaptureRuntimeHealth()}");
                    }
                }
                catch { /* diagnostics must never affect the response */ }

                if (streamingBodyStream != null && !streamingBodyStream.CompleteBody)
                {
                    // Never reuse a connection whose streaming entity was only partially
                    // consumed; unread bytes must not become the next request.
                    try { context.Response.KeepAlive = false; } catch { }
                }
                streamingBodyStream?.Finish();
                if (defenceBodyAudit != null)
                {
                    defenceBodyLength = defenceBodyAudit.BodyLength;
                    defenceBodyHash = defenceBodyAudit.BodySha256;
                    // Streaming bodies are intentionally never retained as audit text.
                    defenceBodyText = null;
                    defenceBodyTruncated = false;
                }

                if (shouldRecordStatistics && apiStatistics != null)
                {
                    requestStopwatch.Stop();
                    int statusCode = context?.Response?.StatusCode > 0 ? context.Response.StatusCode : (int)HttpStatusCode.InternalServerError;
                    apiStatistics.RecordRequest(statsRoute, statsMethod, statusCode, requestStopwatch.Elapsed, matchedRoute);
                }

                // Record everything to OmniDefence
                if (!defenceSkipRecord)
                {
                    var defence = TryGetDefence();
                    if (defence != null)
                    {
                        try
                        {
                            int statusCode = context?.Response?.StatusCode > 0 ? context.Response.StatusCode : (int)HttpStatusCode.InternalServerError;
                            // Map status code to outcome when not already set
                            if (defenceOutcome == RequestOutcome.Success && statusCode >= 400)
                            {
                                defenceOutcome = statusCode == 401 ? RequestOutcome.UnauthRoute
                                                : statusCode == 403 ? RequestOutcome.InsufficientClearance
                                                : statusCode == 404 ? RequestOutcome.NotFound
                                                : statusCode >= 500 ? RequestOutcome.ServerError
                                                : RequestOutcome.ClientError;
                            }
                            var row = new RequestRow
                            {
                                UtcTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                                Ip = defenceIp,
                                Method = statsMethod,
                                Route = statsRoute,
                                Query = string.IsNullOrEmpty(defenceQueryString) ? null : defenceQueryString,
                                StatusCode = statusCode,
                                DurationMs = requestStopwatch.Elapsed.TotalMilliseconds,
                                ProfileId = defenceProfileId,
                                ProfileName = defenceProfileName,
                                ProfileRank = defenceProfileRank,
                                PermKey = defencePermKey,
                                MatchedRoute = matchedRoute,
                                BodyHash = defenceBodyHash,
                                BodyLength = defenceBodyLength,
                                UserAgent = defenceUserAgent,
                                DenyReason = defenceDenyReason,
                                RequestOrigin = defenceRequestOrigin,
                                ClientPage = defenceClientPage,
                                BodyText = defenceBodyText,
                                BodyTruncated = defenceBodyTruncated,
                                HeadersJson = defenceHeadersJson
                            };
                            RedactSensitiveSettingsRequestAudit(row);
                            _ = defence.RecordRequestAsync(row, defenceOutcome);

                            if (defenceSignals != null)
                            {
                                defenceSignals.Route = statsRoute;
                                defenceSignals.Method = statsMethod;
                                defenceSignals.Query = row.Query;
                                defenceSignals.StatusCode = statusCode;
                                defenceSignals.DurationMs = row.DurationMs;
                                defenceSignals.Outcome = defenceOutcome;
                                defenceSignals.DenyReason = defenceDenyReason;
                                defenceSignals.MatchedRoute = matchedRoute;
                                defenceSignals.RequestOrigin = defenceRequestOrigin;
                                defenceSignals.ProfileId = defenceProfileId;
                                defenceSignals.ProfileRank = defenceProfileRank;
                                defenceSignals.ResponseBytes = trace?.ResponseBytes ?? 0;
                                defence.OfferFingerprintSignals(defenceSignals);
                            }
                        }
                        catch { }
                    }
                }

                // Per-profile activity for the profile console. Batch items are recorded one by
                // one by ExecuteBatchItem, so the /batch envelope itself is skipped.
                if (activityProfile != null && profileManager != null
                    && !string.Equals(statsRoute, "/batch", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        int statusCode = context?.Response?.StatusCode > 0 ? context.Response.StatusCode : (int)HttpStatusCode.InternalServerError;
                        profileManager.RecordRequest(activityProfile, activitySession, statsMethod, statsRoute, activityPermission,
                            statusCode, requestStopwatch.Elapsed.TotalMilliseconds, defenceIp, defenceClientPage, defenceDenyReason, viaBatch: false);
                    }
                    catch { /* activity must never affect the request */ }
                }

                if (trace != null)
                {
                    try
                    {
                        trace.Route = statsRoute;
                        trace.Method = statsMethod;
                        trace.Matched = matchedRoute;
                        trace.StatusCode = context?.Response?.StatusCode > 0 ? context.Response.StatusCode : (int)HttpStatusCode.InternalServerError;
                        if (trace.RequestBytes == 0) trace.RequestBytes = defenceBodyLength;
                        trace.Origin = defenceRequestOrigin;
                        trace.ProfileId = defenceProfileId;
                        trace.ProfileName = defenceProfileName;
                        trace.ProfileRank = defenceProfileRank ?? -1;
                        trace.DenyReason = defenceDenyReason;
                        if (defenceOutcome == RequestOutcome.PreBlocked) trace.Denied = true;
                        telemetry?.Record(trace);
                    }
                    catch { /* telemetry must never affect the request */ }
                }
            }
        }
        /// <summary>
        /// The <c>RequestDeniedCode</c> header value. Numbers are stable: the website signs out on
        /// 0, 1, 4, 5 and 6 (authentication failures, status 401) and shows everything else in place.
        /// </summary>
        internal enum DeniedRequestReason
        {
            NoProfile = 0,
            InvalidPassword = 1,
            /// <summary>Signed in but missing the route's permission.</summary>
            TooLowClearance = 2,
            IncorrectHTTPMethod = 3,
            ProfileDisabled = 4,
            SessionRevoked = 5,
            SessionExpired = 6,
            Suspended = 7,
            ReadOnly = 8,
        }

        internal static DeniedRequestReason DeniedCodeFor(AccessDenyReason reason) => reason switch
        {
            AccessDenyReason.NoCredential => DeniedRequestReason.NoProfile,
            AccessDenyReason.InvalidCredential => DeniedRequestReason.InvalidPassword,
            AccessDenyReason.ProfileDisabled => DeniedRequestReason.ProfileDisabled,
            AccessDenyReason.SessionRevoked => DeniedRequestReason.SessionRevoked,
            AccessDenyReason.SessionExpired => DeniedRequestReason.SessionExpired,
            AccessDenyReason.Suspended => DeniedRequestReason.Suspended,
            AccessDenyReason.ReadOnly => DeniedRequestReason.ReadOnly,
            _ => DeniedRequestReason.TooLowClearance,
        };

        /// <summary>
        /// The JSON every refusal carries, for direct requests and /batch items alike. It names
        /// what was missing so the website can explain it in place instead of redirecting.
        /// </summary>
        internal static JObject BuildDenialBody(AccessDecision decision, string route, KMProfileManager.KMProfile? profile)
        {
            var body = new JObject
            {
                ["error"] = decision.IsAuthenticationFailure ? "Unauthorized" : "AccessDenied",
                ["reason"] = decision.Reason.ToString(),
                ["code"] = (int)DeniedCodeFor(decision.Reason),
                ["route"] = route,
            };
            var p = decision.Permission;
            switch (decision.Reason)
            {
                case AccessDenyReason.MissingPermission:
                case AccessDenyReason.ReadOnly:
                    body["permission"] = new JObject
                    {
                        ["key"] = p.Key,
                        ["title"] = p.Title,
                        ["description"] = p.Description,
                        ["service"] = p.Service,
                        ["area"] = p.Area,
                        ["tier"] = p.Tier.ToString(),
                        ["tierValue"] = (int)p.Tier,
                    };
                    body["message"] = decision.Reason == AccessDenyReason.ReadOnly
                        ? "Your profile is read-only right now, so you can look but not change anything."
                        : "You need the \u201c" + p.Title + "\u201d permission (" + p.Service + ").";
                    break;
                case AccessDenyReason.Suspended:
                    body["suspendedUntil"] = profile?.SuspendedUntilUtc;
                    body["suspensionReason"] = profile?.SuspensionReason;
                    body["message"] = "Your access is suspended.";
                    break;
                case AccessDenyReason.ProfileDisabled:
                    body["message"] = "Sign-in is turned off for your profile.";
                    break;
                case AccessDenyReason.SessionRevoked:
                    body["message"] = "This session was signed out.";
                    break;
                case AccessDenyReason.SessionExpired:
                    body["message"] = "Your session expired. Sign in again.";
                    break;
                case AccessDenyReason.InvalidCredential:
                    body["message"] = "Your sign-in is no longer valid.";
                    break;
                default:
                    body["message"] = "Sign in to continue.";
                    break;
            }
            return body;
        }

        /// <summary>401 for "not signed in (any more)", 403 for "signed in but not allowed".</summary>
        private static async Task DenyAccessAsync(UserRequest request, AccessDecision decision, string route)
        {
            var code = DeniedCodeFor(decision.Reason);
            var headers = new NameValueCollection
            {
                { "RequestDeniedReason", code.ToString() },
                { "RequestDeniedCode", ((int)code).ToString() },
                { "Cache-Control", "no-store" },
            };
            var status = decision.IsAuthenticationFailure ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden;
            await request.ReturnResponse(BuildDenialBody(decision, route, request.user).ToString(Formatting.None), "application/json", headers, status);
        }

        private static async Task DenyMethodAsync(UserRequest request, string allowedMethod)
        {
            var headers = new NameValueCollection
            {
                { "RequestDeniedReason", DeniedRequestReason.IncorrectHTTPMethod.ToString() },
                { "RequestDeniedCode", ((int)DeniedRequestReason.IncorrectHTTPMethod).ToString() },
                { "Allow", allowedMethod },
            };
            await request.ReturnResponse(JsonConvert.SerializeObject(new { error = "MethodNotAllowed", allowed = allowedMethod }),
                "application/json", headers, HttpStatusCode.MethodNotAllowed);
        }

        private static async Task ReturnPayloadTooLargeAsync(HttpListenerContext context, long maxBodyBytes)
        {
            try
            {
                HttpListenerResponse response = context.Response;
                if (!response.OutputStream.CanWrite) return;

                byte[] body = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(new
                {
                    error = "Request body too large.",
                    maxBodyBytes
                }));
                response.StatusCode = 413;
                response.ContentType = "application/json";
                response.Headers.Set("Access-Control-Allow-Origin", "*");
                response.Headers.Set("Access-Control-Expose-Headers", "*");
                response.ContentLength64 = body.Length;
                await response.OutputStream.WriteAsync(body);
                response.Close();
            }
            catch
            {
                // A handler may already have closed its response before a late read
                // discovers the overflow. The connection is already safely closed.
                try { context.Response.Abort(); } catch { }
            }
        }

    }
}
