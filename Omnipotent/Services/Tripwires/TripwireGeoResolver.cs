using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Net;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Tripwires
{
    internal sealed class TripwireGeoResolver
    {
        private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(3) };
        private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, TripwireGeoResult Value)> cache = new();
        private readonly TripwireHealth? health;
        private const int MaxCachedAddresses = 20_000;

        public TripwireGeoResolver(TripwireHealth? health = null) => this.health = health;

        /// <summary>
        /// Geo headers set by a reverse proxy on this machine. A visitor can send these headers too, so they are read
        /// only when the request came through the local proxy, and cleaned before they are stored or shown.
        /// </summary>
        public TripwireGeoResult FromHeaders(NameValueCollection headers, bool fromTrustedProxy)
        {
            if (!fromTrustedProxy) return new TripwireGeoResult();
            return new TripwireGeoResult
            {
                CountryCode = Clean(First(headers, "CF-IPCountry", "X-Vercel-IP-Country", "CloudFront-Viewer-Country"), 8),
                Country = Clean(Decode(First(headers, "X-Klive-IP-Country", "X-Vercel-IP-Country-Name")), 96),
                Region = Clean(Decode(First(headers, "X-Klive-IP-Region", "X-Vercel-IP-Country-Region")), 96),
                City = Clean(Decode(First(headers, "X-Klive-IP-City", "X-Vercel-IP-City")), 96),
                Latitude = ParseCoordinate(First(headers, "X-Klive-IP-Latitude", "X-Vercel-IP-Latitude"), 90),
                Longitude = ParseCoordinate(First(headers, "X-Klive-IP-Longitude", "X-Vercel-IP-Longitude"), 180),
                Timezone = Clean(Decode(First(headers, "X-Klive-IP-Timezone", "X-Vercel-IP-Timezone")), 64),
            };
        }

        /// <summary>The same rule OmniDefence uses for X-Forwarded-For: only a proxy on this machine is believed.</summary>
        public static bool IsTrustedProxy(IPAddress? peer)
        {
            string? remote = peer?.ToString();
            return remote == "127.0.0.1" || remote == "::1";
        }

        /// <summary>Drops cached lookups older than a day; called from the service's minute loop.</summary>
        public void PruneCache()
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var pair in cache)
                if (pair.Value.Expires <= now) cache.TryRemove(pair);
        }

        public async Task<TripwireGeoResult> ResolveAsync(string? ip, TripwireGeoResult headerValue, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip, out var address) || IsPrivate(address)) return headerValue;
            if (!string.IsNullOrWhiteSpace(headerValue.City) && !string.IsNullOrWhiteSpace(headerValue.CountryCode)) return headerValue;
            if (cache.TryGetValue(ip, out var cached))
            {
                if (cached.Expires > DateTimeOffset.UtcNow) return Merge(headerValue, cached.Value);
                cache.TryRemove(new KeyValuePair<string, (DateTimeOffset, TripwireGeoResult)>(ip, cached));
            }

            try
            {
                string encoded = Uri.EscapeDataString(ip);
                using var response = await Client.GetAsync(
                    $"https://ipwho.is/{encoded}?fields=success,country_code,country,region,city,latitude,longitude,timezone.id", ct);
                if (!response.IsSuccessStatusCode)
                {
                    health?.GeoFailed($"ipwho.is answered {(int)response.StatusCode}");
                    return headerValue;
                }
                string json = await response.Content.ReadAsStringAsync(ct);
                var body = JObject.Parse(json);
                if ((bool?)body["success"] == false)
                {
                    health?.GeoFailed("ipwho.is: " + ((string?)body["message"] ?? "lookup refused"));
                    return headerValue;
                }
                var value = new TripwireGeoResult
                {
                    CountryCode = (string?)body["country_code"], Country = (string?)body["country"],
                    Region = (string?)body["region"], City = (string?)body["city"],
                    Latitude = (double?)body["latitude"], Longitude = (double?)body["longitude"],
                    Timezone = (string?)body["timezone"]?["id"],
                };
                if (cache.Count >= MaxCachedAddresses) PruneCache();
                if (cache.Count < MaxCachedAddresses) cache[ip] = (DateTimeOffset.UtcNow.AddHours(24), value);
                health?.GeoOk();
                return Merge(headerValue, value);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return headerValue; }
            catch (Exception ex)
            {
                health?.GeoFailed("ipwho.is: " + ex.Message);
                return headerValue;
            }
        }

        private static TripwireGeoResult Merge(TripwireGeoResult preferred, TripwireGeoResult fallback) => new()
        {
            CountryCode = preferred.CountryCode ?? fallback.CountryCode,
            Country = preferred.Country ?? fallback.Country,
            Region = preferred.Region ?? fallback.Region,
            City = preferred.City ?? fallback.City,
            Latitude = preferred.Latitude ?? fallback.Latitude,
            Longitude = preferred.Longitude ?? fallback.Longitude,
            Timezone = preferred.Timezone ?? fallback.Timezone,
        };

        private static string? First(NameValueCollection headers, params string[] names)
            => names.Select(name => headers[name]).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
        private static string? Decode(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            try { return Uri.UnescapeDataString(value); }
            catch (UriFormatException) { return value; }
        }
        private static string? Clean(string? value, int max)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string cleaned = new string(value.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
            if (cleaned.Length > max) cleaned = cleaned[..max];
            return cleaned.Length == 0 ? null : cleaned;
        }
        private static double? ParseCoordinate(string? value, double limit) => double.TryParse(value, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double parsed) && Math.Abs(parsed) <= limit ? parsed : null;
        private static bool IsPrivate(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                return b[0] == 10 || b[0] == 127 || (b[0] == 169 && b[1] == 254)
                    || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168);
            }
            return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.Equals(IPAddress.IPv6Loopback)
                || (ip.GetAddressBytes()[0] & 0xfe) == 0xfc;
        }
    }
}
