using System.Net;
using System.Net.Sockets;
using MimeKit;
using MimeKit.Cryptography;
using Org.BouncyCastle.Crypto;

namespace Omnipotent.Services.KliveMail.Smtp
{
    /// <summary>What is known about a message's From address: one of <see cref="KliveMailSenderTrust"/>'s
    /// verdicts, and one line saying why.</summary>
    internal sealed record SenderVerdict(string Verdict, string Detail);

    /// <summary>
    /// Checks whether the domain in a message's From header stands behind it, as DMARC does: a valid
    /// DKIM signature, or an SPF pass for the envelope sender, from the same organisation as that domain.
    /// It runs after the message is stored and answered, so DNS trouble neither delays nor refuses mail,
    /// and whatever it finds, the message stays in the mailbox.
    /// </summary>
    internal sealed class KliveMailSenderCheck
    {
        internal const int MaxSignatures = 5;
        private const long MaxWaitingBytes = 128L * 1024 * 1024;

        private readonly IMailDns dns;
        private readonly TimeSpan timeout;
        private readonly SemaphoreSlim slots = new(16, 16);
        private long waitingBytes;

        public KliveMailSenderCheck(IMailDns dns, TimeSpan? timeout = null)
        {
            this.dns = dns;
            this.timeout = timeout ?? TimeSpan.FromSeconds(10);
        }

        /// <summary>The verdict; never throws. A message waiting for its check stays in memory, so past a
        /// bounded amount of them the rest are left unchecked.</summary>
        public async Task<SenderVerdict> CheckAsync(MimeMessage message, long size, IPAddress? client, string? envelopeFrom)
        {
            long waiting = Interlocked.Add(ref waitingBytes, size);
            try
            {
                if (waiting - size > MaxWaitingBytes) return Unknown("too much mail was arriving at once");
                using var limit = new CancellationTokenSource(timeout);
                try
                {
                    await slots.WaitAsync(limit.Token);
                    try { return await EvaluateAsync(message, client, envelopeFrom, limit.Token); }
                    finally { slots.Release(); }
                }
                catch (OperationCanceledException) { return Unknown("DNS did not answer in time"); }
                catch (MailDnsException ex) { return Unknown(ex.Message); }
                catch (Exception ex) { return Unknown(ex.GetType().Name + ": " + ex.Message); }
            }
            finally { Interlocked.Add(ref waitingBytes, -size); }
        }

        private static SenderVerdict Unknown(string why) => new(KliveMailSenderTrust.Unknown, why);

        private async Task<SenderVerdict> EvaluateAsync(MimeMessage message, IPAddress? client, string? envelopeFrom, CancellationToken ct)
        {
            // Two From headers or addresses: the one that is signed need not be the one that is shown.
            if (message.Headers.Count(h => h.Id == HeaderId.From) != 1 || message.From.Count != 1
                || message.From[0] is not MailboxAddress from || KliveMailDomains.HostOf(from.Address) is not { } domain)
                return new(KliveMailSenderTrust.Fail, "the message does not have exactly one From address");
            // The stored address is cut at this length, so its last '@' could then name a domain nobody checked.
            if (from.Address.Length > KliveMailMessageStore.MaxHeaderChars)
                return new(KliveMailSenderTrust.Fail, "the From address is longer than any real one");

            var (dkim, dkimWhy) = await CheckDkimAsync(message, domain, ct);
            if (dkim == MailCheck.Pass) return new(KliveMailSenderTrust.Pass, dkimWhy);
            var (spf, spfWhy) = await CheckSpfAsync(client, envelopeFrom, domain, ct);
            if (spf == MailCheck.Pass) return new(KliveMailSenderTrust.Pass, spfWhy);

            string why = dkimWhy + "; " + spfWhy;
            if (dkim == MailCheck.Unknown || spf == MailCheck.Unknown) return Unknown(why);
            if (dkim == MailCheck.Fail || spf == MailCheck.Fail) return new(KliveMailSenderTrust.Fail, why);
            // Nothing vouches for the domain. That is only suspicious when the domain says its mail is vouched for.
            foreach (string name in new[] { domain, KliveMailDomains.RegistrableDomain(domain) }.Distinct())
                if ((await dns.TxtAsync("_dmarc." + name, ct)).Any(t => t.StartsWith("v=DMARC1", StringComparison.OrdinalIgnoreCase)))
                    return new(KliveMailSenderTrust.Fail, why + $"; {name} publishes DMARC");
            return new(KliveMailSenderTrust.None, why);
        }

        private async Task<(MailCheck, string)> CheckDkimAsync(MimeMessage message, string domain, CancellationToken ct)
        {
            // Only a signature of the From domain's own organisation says anything about the From address.
            var signatures = message.Headers.Where(h => h.Id == HeaderId.DkimSignature)
                .Select(h => (Header: h, Tags: TagsOf(h.Value)))
                .Where(s => KliveMailDomains.HostOf(s.Tags.GetValueOrDefault("d")) is { } signer && KliveMailDomains.SameOrganisation(signer, domain))
                .Take(MaxSignatures).ToList();
            if (signatures.Count == 0) return (MailCheck.None, $"no DKIM signature of {domain}");

            var verifier = new DkimVerifier(new KeyLocator(dns));
            var result = MailCheck.Fail;
            string why = $"the DKIM signature of {domain} is not valid";
            foreach (var (header, tags) in signatures)
            {
                string signer = KliveMailDomains.HostOf(tags["d"])!;
                if (tags.ContainsKey("l"))
                {
                    // Anything can be appended to a body that is only signed in part.
                    result = MailCheck.Unknown;
                    why = $"the DKIM signature of {signer} covers only part of the body";
                    continue;
                }
                try
                {
                    if (await verifier.VerifyAsync(message, header, ct)) return (MailCheck.Pass, $"DKIM signature of {signer} is valid");
                }
                catch (MailDnsException ex)
                {
                    result = MailCheck.Unknown;
                    why = $"the DKIM key of {signer} could not be read ({ex.Message})";
                }
                // A malformed signature or key vouches for nothing.
                catch (Exception ex) when (ex is not OperationCanceledException) { }
            }
            return (result, why);
        }

        private async Task<(MailCheck, string)> CheckSpfAsync(IPAddress? client, string? envelopeFrom, string domain, CancellationToken ct)
        {
            if (KliveMailDomains.HostOf(envelopeFrom) is not { } sender) return (MailCheck.None, "no envelope sender for SPF");
            if (!KliveMailDomains.SameOrganisation(sender, domain)) return (MailCheck.None, $"the envelope sender is at {sender}");
            // Behind a router that hides the sender's address, every real mail would look forged.
            if (client == null || IsLocal(client)) return (MailCheck.Unknown, "the sending server's address is not known, so SPF was not checked");
            var result = await KliveMailSpf.CheckAsync(dns, client, envelopeFrom!, sender, ct);
            return (result, result switch
            {
                MailCheck.Pass => $"SPF of {sender} lists the sending server",
                MailCheck.Fail => $"SPF of {sender} does not list the sending server {client}",
                MailCheck.None => $"{sender} publishes no SPF",
                _ => $"the SPF record of {sender} could not be evaluated",
            });
        }

        private static bool IsLocal(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            if (IPAddress.IsLoopback(address)) return true;
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                return address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal || address.IsIPv6SiteLocal;
            byte[] b = address.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and < 32) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and < 128);
        }

        private static Dictionary<string, string> TagsOf(string signature)
        {
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string tag in signature.Split(';'))
                if (tag.IndexOf('=') is var eq and > 0)
                    tags.TryAdd(tag[..eq].Trim(), string.Concat(tag[(eq + 1)..].Where(c => !char.IsWhiteSpace(c))));
            return tags;
        }

        private sealed class KeyLocator : DkimPublicKeyLocatorBase
        {
            private readonly IMailDns dns;
            public KeyLocator(IMailDns dns) { this.dns = dns; }

            public override AsymmetricKeyParameter LocatePublicKey(string methods, string domain, string selector, CancellationToken cancellationToken = default)
                => LocatePublicKeyAsync(methods, domain, selector, cancellationToken).GetAwaiter().GetResult();

            public override async Task<AsymmetricKeyParameter> LocatePublicKeyAsync(string methods, string domain, string selector, CancellationToken cancellationToken = default)
            {
                var records = await dns.TxtAsync($"{selector}._domainkey.{domain}", cancellationToken);
                return GetPublicKey(records.FirstOrDefault(r => r.Contains("p=", StringComparison.Ordinal))
                    ?? throw new FormatException($"{domain} publishes no DKIM key {selector}"));
            }
        }
    }
}
