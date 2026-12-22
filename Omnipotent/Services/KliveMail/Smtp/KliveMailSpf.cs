using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveMail.Smtp
{
    internal enum MailCheck { None, Pass, Fail, Unknown }

    /// <summary>
    /// Whether a domain's SPF record (RFC 7208) lets an address send mail for it. Fail covers every
    /// "not listed" answer (fail, softfail, neutral); Unknown is a record that cannot be evaluated.
    /// DNS failures are thrown.
    /// </summary>
    internal sealed class KliveMailSpf
    {
        // The RFC's limits: they also stop a hostile record from making this server send DNS queries for ever.
        private const int MaxLookups = 10;
        private const int MaxMxHosts = 10;

        private readonly IMailDns dns;
        private readonly IPAddress client;
        private readonly string sender;
        private readonly CancellationToken ct;
        private int lookups;
        private bool skippedPtr;

        private KliveMailSpf(IMailDns dns, IPAddress client, string sender, CancellationToken ct)
        {
            this.dns = dns;
            this.client = client;
            this.sender = sender;
            this.ct = ct;
        }

        public static async Task<MailCheck> CheckAsync(IMailDns dns, IPAddress client, string sender, string domain, CancellationToken ct)
        {
            var run = new KliveMailSpf(dns, client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client, sender, ct);
            var result = await run.EvaluateAsync(domain);
            // "ptr" is not evaluated (the RFC says not to publish it), so "not listed" is no longer certain.
            return result == MailCheck.Fail && run.skippedPtr ? MailCheck.Unknown : result;
        }

        private static readonly Regex Modifier = new(@"^([a-z][a-z0-9\-_.]*)=(.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Mechanism = new(@"^([+\-~?]?)([a-z0-9]+)(?::(.*?))?(?:/(\d{1,3}))?(?://(\d{1,3}))?$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private async Task<MailCheck> EvaluateAsync(string domain)
        {
            var records = (await dns.TxtAsync(domain, ct))
                .Where(t => t.Equals("v=spf1", StringComparison.OrdinalIgnoreCase) || t.StartsWith("v=spf1 ", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (records.Count == 0) return MailCheck.None;
            if (records.Count > 1) return MailCheck.Unknown;

            string? redirect = null;
            foreach (string term in records[0].Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                if (Modifier.Match(term) is { Success: true } modifier)
                {
                    if (modifier.Groups[1].Value.Equals("redirect", StringComparison.OrdinalIgnoreCase)) redirect = modifier.Groups[2].Value;
                    continue;
                }
                var match = Mechanism.Match(term);
                if (!match.Success) return MailCheck.Unknown;
                bool? listed = await MatchesAsync(match, domain);
                if (listed == null) return MailCheck.Unknown;
                if (listed.Value) return match.Groups[1].Value is "" or "+" ? MailCheck.Pass : MailCheck.Fail;
            }
            if (redirect == null) return MailCheck.Fail;
            if (++lookups > MaxLookups) return MailCheck.Unknown;
            var redirected = await EvaluateAsync(Expand(redirect, domain));
            return redirected == MailCheck.None ? MailCheck.Unknown : redirected;
        }

        /// <summary>Whether one mechanism covers the client; null when the record is broken.</summary>
        private async Task<bool?> MatchesAsync(Match term, string domain)
        {
            string name = term.Groups[2].Value.ToLowerInvariant();
            string value = term.Groups[3].Value;
            if (name == "all") return true;
            if (name is "ip4" or "ip6")
            {
                if (!IPAddress.TryParse(value, out var network)) return null;
                return Covers(network, term.Groups[4].Value);
            }
            if (name is not ("include" or "a" or "mx" or "exists" or "ptr")) return null;
            if (++lookups > MaxLookups) return null;
            string target = value.Length == 0 ? domain : Expand(value, domain);
            string prefix = client.AddressFamily == AddressFamily.InterNetworkV6 ? term.Groups[5].Value : term.Groups[4].Value;
            switch (name)
            {
                case "include":
                    return value.Length == 0 ? null : await EvaluateAsync(target) switch
                    {
                        MailCheck.Pass => true,
                        MailCheck.Fail => false,
                        _ => null,
                    };
                case "exists":
                    return value.Length == 0 ? null : (await dns.AddressesAsync(target, false, ct)).Count > 0;
                case "a":
                    return await HostCoversAsync(target, prefix);
                case "mx":
                    foreach (string host in (await dns.MxAsync(target, ct)).Take(MaxMxHosts))
                        if (await HostCoversAsync(host, prefix)) return true;
                    return false;
                default:
                    skippedPtr = true;
                    return false;
            }
        }

        private async Task<bool> HostCoversAsync(string host, string prefix)
            => (await dns.AddressesAsync(host, client.AddressFamily == AddressFamily.InterNetworkV6, ct)).Any(a => Covers(a, prefix));

        private bool Covers(IPAddress network, string prefix)
        {
            if (network.AddressFamily != client.AddressFamily) return false;
            byte[] a = network.GetAddressBytes(), b = client.GetAddressBytes();
            int bits = prefix.Length == 0 ? a.Length * 8 : Math.Min(int.Parse(prefix), a.Length * 8);
            for (int i = 0; i < bits; i++)
                if (((a[i / 8] ^ b[i / 8]) & (0x80 >> (i % 8))) != 0) return false;
            return true;
        }

        private static readonly Regex Macro = new(@"%(?:\{([a-z])(\d*)(r?)([.\-+,/_=]*)\}|([%_\-]))", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>Large senders list their servers through these ("exists:%{i}._spf.example.com").</summary>
        internal string Expand(string spec, string domain)
        {
            string expanded = Macro.Replace(spec, m =>
            {
                if (m.Groups[5].Success) return m.Groups[5].Value switch { "_" => " ", "-" => "%20", _ => "%" };
                int at = sender.LastIndexOf('@');
                string value = m.Groups[1].Value.ToLowerInvariant() switch
                {
                    "s" => sender,
                    "l" => at > 0 ? sender[..at] : "postmaster",
                    "o" => sender[(at + 1)..],
                    "d" => domain,
                    "i" => client.AddressFamily == AddressFamily.InterNetworkV6
                        ? string.Join('.', Convert.ToHexString(client.GetAddressBytes()).ToLowerInvariant().ToCharArray())
                        : client.ToString(),
                    "v" => client.AddressFamily == AddressFamily.InterNetworkV6 ? "ip6" : "in-addr",
                    _ => "unknown",
                };
                string[] parts = value.Split(m.Groups[4].Length > 0 ? m.Groups[4].Value.ToCharArray() : new[] { '.' });
                if (m.Groups[3].Length > 0) Array.Reverse(parts);
                if (int.TryParse(m.Groups[2].Value, out int keep) && keep > 0 && keep < parts.Length) parts = parts[^keep..];
                return string.Join('.', parts);
            });
            while (expanded.Length > 253 && expanded.IndexOf('.') is var dot and > 0) expanded = expanded[(dot + 1)..];
            return expanded;
        }
    }
}
