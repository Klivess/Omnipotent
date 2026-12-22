using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveMail
{
    /// <summary>Which names on the internet belong together, near enough without the public-suffix list.</summary>
    internal static class KliveMailDomains
    {
        // Hosts that give each customer a name of their own: the customer is the site, not the host.
        private static readonly HashSet<string> SharedHosts = new(StringComparer.OrdinalIgnoreCase)
        {
            "github.io", "gitlab.io", "vercel.app", "netlify.app", "pages.dev", "workers.dev", "web.app", "firebaseapp.com",
            "herokuapp.com", "azurewebsites.net", "appspot.com", "onrender.com", "fly.dev", "blogspot.com", "myshopify.com",
            "ngrok.io", "ngrok.app", "repl.co", "replit.app", "glitch.me", "surge.sh",
        };
        // Second-level names registries sell under, as in example.co.uk and example.com.au.
        private static readonly HashSet<string> RegistryLabels = new(StringComparer.OrdinalIgnoreCase)
        {
            "co", "com", "net", "org", "gov", "edu", "ac", "ne", "or", "go", "me", "ltd", "plc",
        };

        /// <summary>The part of a host its owner registered: the last two labels, or three under a
        /// country's second-level name or a shared host.</summary>
        internal static string RegistrableDomain(string host)
        {
            host = host.TrimEnd('.');
            string[] labels = host.Split('.');
            if (labels.Length <= 2 || IPAddress.TryParse(host, out _)) return host;
            bool threeLabels = (labels[^1].Length == 2 && RegistryLabels.Contains(labels[^2]))
                || SharedHosts.Contains(labels[^2] + "." + labels[^1]);
            return string.Join('.', labels[(threeLabels ? ^3 : ^2)..]);
        }

        /// <summary>Whether a host belongs to the expected site. A filter with a domain compares registrable
        /// domains (mail.instagram.com and www.instagram.com are one site); a bare word must be the main label of
        /// the host's registrable domain ("tumblr" is www.tumblr.com, not tumblr.evil.net or tumblr-verify.com).</summary>
        internal static bool IsOnSite(string host, string site)
        {
            string domain = RegistrableDomain(host);
            site = site.Trim().Trim('.');
            if (site.Contains('.')) return string.Equals(domain, RegistrableDomain(site), StringComparison.OrdinalIgnoreCase);
            string word = Regex.Replace(site, "\\s+", "");
            return word.Length > 0 && domain.Contains('.')
                && string.Equals(domain[..domain.IndexOf('.')], word, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Whether two mail domains have one owner. One inside the other does; two side by side only
        /// when the name above them is clearly not a registry's own (shop.gob.mx and evil.gob.mx are strangers).</summary>
        internal static bool SameOrganisation(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            string shared = RegistrableDomain(a);
            if (!shared.Contains('.') || !string.Equals(shared, RegistrableDomain(b), StringComparison.OrdinalIgnoreCase)) return false;
            if (a.EndsWith("." + b, StringComparison.OrdinalIgnoreCase) || b.EndsWith("." + a, StringComparison.OrdinalIgnoreCase)) return true;
            string[] labels = shared.Split('.');
            return labels.Length > 2 || labels[1].Length > 2 || labels[0].Length > 4;
        }

        /// <summary>The host of an address or a bare host, lowercased and in its ASCII form; null when there is none.</summary>
        internal static string? HostOf(string? address)
        {
            string host = (address ?? "").Trim();
            host = host[(host.LastIndexOf('@') + 1)..].Trim().TrimEnd('.').ToLowerInvariant();
            try { if (host.Any(c => c > 127)) host = new IdnMapping().GetAscii(host); }
            catch (ArgumentException) { return null; }
            return host.Length is > 0 and <= 253 && host.Contains('.') && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_') ? host : null;
        }
    }
}
