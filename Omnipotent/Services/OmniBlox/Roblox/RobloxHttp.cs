using System.Net;
using System.Net.Http.Headers;

namespace Omnipotent.Services.OmniBlox.Roblox
{
    /// <summary>A Roblox API call failed in a way the caller should hear about (status + body).</summary>
    public sealed class RobloxApiException : Exception
    {
        public RobloxApiException(string endpoint, HttpStatusCode status, string body, string? hint = null)
            : base($"{endpoint} → {(int)status} {status}: {Trim(body)}{(hint == null ? "" : " — " + hint)}")
        {
            Endpoint = endpoint;
            Status = status;
            Body = body;
        }

        public string Endpoint { get; }
        public HttpStatusCode Status { get; }
        public string Body { get; }
        public bool IsAuth => Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
        public bool IsNotFound => Status == HttpStatusCode.NotFound;

        private static string Trim(string body) => body.Length <= 400 ? body : body[..400] + "…";
    }

    /// <summary>The key is not configured, so an Open Cloud call cannot even be attempted.</summary>
    public sealed class RobloxKeyMissingException : Exception
    {
        public RobloxKeyMissingException(string capability)
            : base($"No Roblox Open Cloud API key is configured (OmniSetting OmniBlox_RobloxApiKey), so {capability} is unavailable.") { }
    }

    public sealed record RobloxResponse(HttpStatusCode Status, string Body, byte[] Bytes, HttpResponseHeaders Headers, HttpContentHeaders? ContentHeaders)
    {
        public bool Ok => (int)Status is >= 200 and < 300;
    }

    /// <summary>
    /// A multipart body Roblox's edge firewall lets through. .NET's own MultipartFormDataContent quotes its
    /// boundary (<c>boundary="…"</c>): valid HTTP, but the firewall in front of developer products answers that
    /// with 403 9009 "WAF Blocked Request" before the key is even checked, so no product could be changed or taken
    /// off sale. The boundary here is a bare token that never needs quoting, and parts carry quoted names and a
    /// plain filename (no <c>filename*</c>, which RFC 7578 forbids in form data).
    /// </summary>
    public static class RobloxForm
    {
        public static MultipartFormDataContent Create()
        {
            string boundary = "omniblox" + Guid.NewGuid().ToString("N");
            var form = new MultipartFormDataContent(boundary);
            form.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=" + boundary);
            return form;
        }

        public static void AddText(MultipartFormDataContent form, string name, string value)
        {
            var part = new StringContent(value);
            part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = Quote(name) };
            form.Add(part);
        }

        public static void AddJson(MultipartFormDataContent form, string name, string json)
        {
            var part = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = Quote(name) };
            form.Add(part);
        }

        public static void AddFile(MultipartFormDataContent form, string name, byte[] content, string contentType, string fileName)
        {
            var part = new ByteArrayContent(content);
            part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
            part.Headers.ContentDisposition = new ContentDispositionHeaderValue("form-data") { Name = Quote(name), FileName = Quote(fileName) };
            form.Add(part);
        }

        private static string Quote(string s) => "\"" + s.Replace("\"", "") + "\"";
    }

    /// <summary>
    /// How far an upload has got: which try this is, how much of the file the connection has taken, and why the try
    /// before it failed (null on the first).
    /// </summary>
    public sealed record UploadStep(int Attempt, int MaxAttempts, long Sent, long Total, string? Problem);

    /// <summary>A file sent as a request's whole body, reporting as it goes.</summary>
    public sealed record RobloxUpload(byte[] Bytes, string ContentType, Action<UploadStep>? Progress);

    /// <summary>A request body written in small pieces, so that how much has gone is known while it is going.</summary>
    internal sealed class UploadContent : HttpContent
    {
        private const int Piece = 64 * 1024;
        private readonly byte[] bytes;
        private readonly Action<long> moved;

        public UploadContent(byte[] bytes, string contentType, Action<long> moved)
        {
            this.bytes = bytes;
            this.moved = moved;
            Headers.ContentType = new MediaTypeHeaderValue(contentType);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            for (int at = 0; at < bytes.Length; at += Piece)
            {
                int size = Math.Min(Piece, bytes.Length - at);
                await stream.WriteAsync(bytes.AsMemory(at, size), ct);
                moved(at + size);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = bytes.Length;
            return true;
        }
    }

    /// <summary>
    /// Shared transport for every Roblox call: per-endpoint-family rate buckets (kept well under the
    /// published limits, since one key serves the whole studio), retries with exponential backoff on
    /// 429 / 5xx / transport errors, and Retry-After when Roblox sends it.
    /// </summary>
    public sealed class RobloxHttp
    {
        private readonly HttpClient http;
        private readonly Func<DateTime> clock;
        private readonly Func<TimeSpan, CancellationToken, Task> delay;
        private readonly Dictionary<string, RateBucket> buckets = new(StringComparer.Ordinal);
        private readonly object sync = new();

        public const string UserAgent = "OmniBlox/1.0 (+https://klive.dev)";

        public RobloxHttp(HttpClient http, Func<DateTime>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            this.http = http;
            this.clock = clock ?? (() => DateTime.UtcNow);
            this.delay = delay ?? Task.Delay;
        }

        /// <summary>How long one try of a call may take, and how long Roblox may take to answer once it has a whole upload.</summary>
        public TimeSpan AnswerWithin { get; init; } = TimeSpan.FromSeconds(100);

        /// <summary>
        /// How long an upload may go without a byte moving. The whole upload used to share the 100 seconds: a dressed
        /// place is over 20 MB, so on a busy connection every try was cut off part-way and started again from nothing.
        /// </summary>
        public TimeSpan UploadStall { get; init; } = TimeSpan.FromSeconds(60);

        public static HttpClient CreateDefaultClient()
        {
            var handler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                PooledConnectionLifetime = TimeSpan.FromMinutes(10),
                // No shared cookie jar: the owner's Roblox session goes only on the calls that add it themselves
                // (RobloxSessionClient), never on public or Open Cloud requests.
                UseCookies = false,
            };
            var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan }; // SendAsync limits every try itself
            client.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            return client;
        }

        /// <summary>Requests per minute allowed per bucket (a fraction of each published limit).</summary>
        public static readonly IReadOnlyDictionary<string, int> PerMinute = new Dictionary<string, int>
        {
            ["public"] = 120,
            ["toolbox"] = 300,
            ["thumbnails"] = 120,
            ["asset-delivery"] = 300,
            ["asset-create"] = 60,
            ["asset-operation"] = 120,
            ["publish"] = 20,
            ["universe"] = 60,
            ["game-pass"] = 120,
            ["developer-product"] = 90,
            ["luau-create"] = 4,
            ["luau-read"] = 120,
            ["luau-logs"] = 30,
            ["analytics"] = 60,
            ["session"] = 30,
            ["session-upload"] = 6,
            ["session-create"] = 2,
            ["quick-login"] = 30,
            ["cdn"] = 600,
        };

        /// <param name="upload">The body, when it is a file whose progress matters; it replaces whatever body <paramref name="build"/> sets.</param>
        public async Task<RobloxResponse> SendAsync(string bucket, Func<HttpRequestMessage> build, CancellationToken ct, int maxAttempts = 4, RobloxUpload? upload = null)
        {
            Exception? lastError = null;
            string? problem = null;
            long total = upload?.Bytes.Length ?? 0;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                await AcquireAsync(bucket, ct);
                HttpResponseMessage? response = null;
                long sent = 0;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(upload == null ? AnswerWithin : UploadStall);
                try
                {
                    using var request = build();
                    if (upload != null)
                    {
                        int number = attempt;
                        string? before = problem;
                        upload.Progress?.Invoke(new UploadStep(number, maxAttempts, 0, total, before));
                        request.Content = new UploadContent(upload.Bytes, upload.ContentType, now =>
                        {
                            Volatile.Write(ref sent, now);
                            // Every piece that moves buys more time; the last one starts the wait for Roblox's answer.
                            try { limit.CancelAfter(now < total ? UploadStall : AnswerWithin); }
                            catch (ObjectDisposedException) { return; } // Roblox answered before it had the whole file
                            upload.Progress?.Invoke(new UploadStep(number, maxAttempts, now, total, before));
                        });
                    }
                    response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, limit.Token);
                    byte[] bytes = await response.Content.ReadAsByteArrayAsync(limit.Token);
                    string body = LooksTextual(response.Content.Headers.ContentType) ? System.Text.Encoding.UTF8.GetString(bytes) : "";
                    var result = new RobloxResponse(response.StatusCode, body, bytes, response.Headers, response.Content.Headers);
                    if (IsRetryable(response.StatusCode) && attempt < maxAttempts)
                    {
                        problem = $"Roblox answered {(int)response.StatusCode} {response.StatusCode}";
                        await delay(Backoff(attempt, response.Headers.RetryAfter), ct);
                        continue;
                    }
                    return result;
                }
                catch (HttpRequestException ex) when (attempt < maxAttempts)
                {
                    lastError = ex;
                    problem = ex.Message;
                    await delay(Backoff(attempt, null), ct);
                }
                catch (OperationCanceledException ex) when (!ct.IsCancellationRequested) // out of time, not our caller
                {
                    problem = upload != null && Volatile.Read(ref sent) < total
                        ? $"the upload stopped after {Megabytes(Volatile.Read(ref sent))} of {Megabytes(total)} MB and did not move again for {UploadStall.TotalSeconds:0} seconds"
                        : $"Roblox did not answer within {AnswerWithin.TotalSeconds:0} seconds";
                    // The type callers have always caught for a call that ran out of time.
                    lastError = new TaskCanceledException(problem, ex);
                    if (attempt == maxAttempts) throw lastError;
                    await delay(Backoff(attempt, null), ct);
                }
                finally
                {
                    response?.Dispose();
                }
            }
            throw lastError ?? new HttpRequestException("Roblox request failed.");
        }

        private static string Megabytes(long bytes) => (bytes / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);

        private static bool IsRetryable(HttpStatusCode status) =>
            status == HttpStatusCode.TooManyRequests || (int)status >= 500;

        private static bool LooksTextual(MediaTypeHeaderValue? type)
        {
            string media = type?.MediaType ?? "";
            return media.Length == 0 || media.Contains("json") || media.StartsWith("text/") || media.Contains("xml");
        }

        internal static TimeSpan Backoff(int attempt, RetryConditionHeaderValue? retryAfter)
        {
            if (retryAfter?.Delta is TimeSpan d && d > TimeSpan.Zero) return d < TimeSpan.FromMinutes(2) ? d : TimeSpan.FromMinutes(2);
            return TimeSpan.FromSeconds(Math.Pow(2, attempt - 1)); // 1s, 2s, 4s — Roblox's own advice
        }

        private async Task AcquireAsync(string bucket, CancellationToken ct)
        {
            while (true)
            {
                TimeSpan wait;
                lock (sync)
                {
                    if (!buckets.TryGetValue(bucket, out var b))
                    {
                        b = new RateBucket(PerMinute.TryGetValue(bucket, out int perMinute) ? perMinute : 60);
                        buckets[bucket] = b;
                    }
                    wait = b.TryTake(clock());
                }
                if (wait <= TimeSpan.Zero) return;
                await delay(wait, ct);
            }
        }

        /// <summary>A sliding one-minute window of request timestamps.</summary>
        private sealed class RateBucket
        {
            private readonly int perMinute;
            private readonly Queue<DateTime> taken = new();

            public RateBucket(int perMinute) => this.perMinute = Math.Max(1, perMinute);

            public TimeSpan TryTake(DateTime now)
            {
                while (taken.Count > 0 && now - taken.Peek() >= TimeSpan.FromMinutes(1)) taken.Dequeue();
                if (taken.Count < perMinute)
                {
                    taken.Enqueue(now);
                    return TimeSpan.Zero;
                }
                var wait = taken.Peek().AddMinutes(1) - now;
                return wait > TimeSpan.Zero ? wait : TimeSpan.FromMilliseconds(10);
            }
        }
    }
}
