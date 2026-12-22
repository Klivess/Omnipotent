using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.KliveRAG.Web
{
    /// <summary>
    /// Fetches a single web page as text/html or text/plain, with hard caps (timeout, body size,
    /// content type) so a hostile or huge URL can't hang or balloon the index. Honest User-Agent.
    /// Reads the public internet only: agents choose these URLs, sometimes from what a page told them, and
    /// the text goes into the shared index, so this machine and its network are never fetched.
    /// </summary>
    public sealed class WebFetcher
    {
        private const long MaxBytes = 2L * 1024 * 1024; // 2 MB
        private const string UserAgent = "Omnipotent-KliveRAG/1.0 (+personal assistant; contact: Klives)";

        private readonly HttpClient http;

        /// <summary><paramref name="shared"/> is not used for pages: the address check lives in the connection handler.</summary>
        public WebFetcher(HttpClient shared) : this(IsPublicAddress) { }

        internal WebFetcher(Func<IPAddress, bool> mayConnect)
        {
            // Every connection passes through here, redirects included, and goes to the address that was checked,
            // so neither a redirect nor a changed DNS answer gets around it. A proxy would connect on our behalf.
            http = new HttpClient(new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectCallback = async (context, ct) =>
                {
                    var resolved = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
                    var allowed = resolved.Where(mayConnect).ToArray();
                    if (resolved.Length > 0 && allowed.Length == 0) throw new NotPublicException();
                    var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
                        return new NetworkStream(socket, ownsSocket: true);
                    }
                    catch { socket.Dispose(); throw; }
                },
            });
        }

        private sealed class NotPublicException : IOException { }

        /// <summary>True for addresses on the public internet; false for loopback, private, link-local (cloud
        /// metadata included), carrier NAT, multicast, reserved, and IPv6 ranges that wrap an IPv4 address.</summary>
        internal static bool IsPublicAddress(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            byte[] b = address.GetAddressBytes();
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                return !(b[0] is 0 or 10 or 127 or >= 224
                    || (b[0] == 100 && b[1] is >= 64 and <= 127)
                    || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 172 && b[1] is >= 16 and <= 31)
                    || (b[0] == 192 && b[1] == 168)
                    || (b[0] == 192 && b[1] == 0 && b[2] is 0 or 2)
                    || (b[0] == 198 && b[1] is 18 or 19)
                    || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                    || (b[0] == 203 && b[1] == 0 && b[2] == 113));
            }
            // IPv6 hands out global addresses from 2000::/3 only; 2001::/23 (Teredo) and 2002::/16 (6to4) are tunnels.
            return (b[0] & 0xE0) == 0x20
                && !(b[0] == 0x20 && b[1] == 0x01 && (b[2] < 2 || (b[2] == 0x0D && b[3] == 0xB8)))
                && !(b[0] == 0x20 && b[1] == 0x02);
        }

        public sealed class FetchResult
        {
            public int Status;
            public string? Html;
            public string? ContentType;
            public string? Error;
            /// <summary>The URL leads to an address that is not on the public internet; nothing was fetched.</summary>
            public bool Refused;
            public bool Ok => Error == null && Html != null;
        }

        public async Task<FetchResult> FetchAsync(string url, CancellationToken ct)
        {
            var result = new FetchResult();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            {
                result.Error = "Invalid or non-http(s) URL.";
                return result;
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml,text/plain;q=0.9,*/*;q=0.5");

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                result.Status = (int)resp.StatusCode;

                string? mediaType = resp.Content.Headers.ContentType?.MediaType;
                result.ContentType = mediaType;
                if (!resp.IsSuccessStatusCode) { result.Error = $"HTTP {result.Status}."; return result; }
                if (mediaType != null && mediaType != "text/html" && mediaType != "application/xhtml+xml" && mediaType != "text/plain")
                {
                    result.Error = $"Unsupported content type '{mediaType}'.";
                    return result;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(timeout.Token);
                var buffer = new byte[81920];
                using var ms = new System.IO.MemoryStream();
                int read;
                while ((read = await stream.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    ms.Write(buffer, 0, read);
                    if (ms.Length > MaxBytes) { result.Error = "Body exceeds 2 MB cap."; return result; }
                }
                result.Html = System.Text.Encoding.UTF8.GetString(ms.ToArray());
                return result;
            }
            catch (HttpRequestException ex) when (ex.InnerException is NotPublicException)
            {
                result.Refused = true;
                result.Error = "That URL leads to a local or private network address. Page fetching reads the public web only.";
                return result;
            }
            catch (Exception ex) { result.Error = $"Fetch failed: {ex.Message}"; return result; }
        }
    }
}
