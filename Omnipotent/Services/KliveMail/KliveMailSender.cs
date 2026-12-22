using System.Net;
using System.Net.Mail;
using System.Text.RegularExpressions;
using Omnipotent.Services.AccountRegistry;

namespace Omnipotent.Services.KliveMail
{
    /// <summary>
    /// Outbound mail for @klive.dev through a relay whose credentials live in the shared account
    /// registry. KliveMail's own SMTP server is receive-only, so before this existed an agent could
    /// read verification codes but could not answer a single email — which quietly made whole
    /// strategies (outreach, applications, replies) impossible to execute.
    ///
    /// Delivery goes through a provider relay rather than direct-to-MX on purpose: mail sent
    /// straight from a residential address is refused or silently binned by nearly every receiver,
    /// so "sent" would be a lie. A relay makes the send verifiable.
    /// </summary>
    public static class KliveMailSender
    {
        public sealed record RelaySettings(string Host, int Port, string Username, string Password, string FromAddress, string ServiceKey, string AccountID = "", string IgnoredHost = "");

        /// <summary>Registry services an outbound relay may be filed under.</summary>
        public static readonly IReadOnlyList<string> RelayServiceKeys =
            new[] { "smtp", "sendgrid", "mailgun", "brevo", "sendinblue", "resend", "mailjet", "postmark", "zoho", "gmail" };

        /// <summary>Sensible host/port for providers whose account only stores an API key.</summary>
        public static (string Host, int Port, string Username)? WellKnownRelay(string serviceKey) =>
            serviceKey.ToLowerInvariant() switch
            {
                "sendgrid" => ("smtp.sendgrid.net", 587, "apikey"),
                "mailgun" => ("smtp.mailgun.org", 587, ""),
                "brevo" or "sendinblue" => ("smtp-relay.brevo.com", 587, ""),
                "resend" => ("smtp.resend.com", 587, "resend"),
                "mailjet" => ("in-v3.mailjet.com", 587, ""),
                "postmark" => ("smtp.postmarkapp.com", 587, ""),
                "zoho" => ("smtp.zoho.com", 587, ""),
                "gmail" => ("smtp.gmail.com", 587, ""),
                _ => null,
            };

        /// <summary>
        /// The domains a provider's SMTP hosts live on; any host under one of them is its own. Zoho
        /// runs one per data centre, and an account of one cannot log in at another.
        /// </summary>
        private static readonly IReadOnlyDictionary<string, string[]> ProviderDomains =
            new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
            {
                ["sendgrid"] = new[] { "sendgrid.net", "sendgrid.com" },
                ["mailgun"] = new[] { "mailgun.org", "mailgun.com" },
                ["brevo"] = new[] { "brevo.com", "sendinblue.com" },
                ["sendinblue"] = new[] { "brevo.com", "sendinblue.com" },
                ["resend"] = new[] { "resend.com" },
                ["mailjet"] = new[] { "mailjet.com" },
                ["postmark"] = new[] { "postmarkapp.com" },
                ["zoho"] = new[] { "zoho.com", "zoho.eu", "zoho.in", "zoho.com.au", "zoho.jp", "zoho.uk", "zoho.sa", "zoho.com.cn", "zohocloud.ca" },
                ["gmail"] = new[] { "gmail.com", "googlemail.com" },
            };

        private static readonly Regex AddressPattern = new(
            @"^[^@\s<>,;]+@[^@\s<>,;]+\.[A-Za-z]{2,}$", RegexOptions.Compiled);

        public static bool IsValidAddress(string? address) =>
            !string.IsNullOrWhiteSpace(address) && AddressPattern.IsMatch(address.Trim());

        public static bool IsOwnDomain(string? address) =>
            IsValidAddress(address) && address!.Trim().EndsWith("@" + Persistence.KliveMailRepository.MailDomain, StringComparison.OrdinalIgnoreCase);

        /// <summary>A From (or Reply-To) KliveMail may claim: one of its own addresses, or the relay's own sender.</summary>
        public static bool IsAllowedSender(string? address, RelaySettings relay) =>
            IsOwnDomain(address)
            || (IsValidAddress(address) && string.Equals(address!.Trim(), relay.FromAddress, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The accounts to try as the relay, best first. A pinned account is the only candidate. Otherwise
        /// Active accounts only (a Banned or Dead relay must give way to its replacement), the established
        /// relay first (an account registered later cannot take its place), then Klives's own, then the
        /// ones KliveAgent registered for him, then the Stewards', each oldest first. The provider key
        /// says nothing about which one is the relay.
        /// </summary>
        public static List<RegisteredAccount> OrderRelayCandidates(IEnumerable<RegisteredAccount> accounts, string? pinnedAccountID, string? establishedAccountID)
        {
            var active = accounts.Where(a => a.Status == AccountStatus.Active).ToList();
            if (!string.IsNullOrWhiteSpace(pinnedAccountID))
                return active.Where(a => a.AccountID == pinnedAccountID.Trim()).Take(1).ToList();
            return active
                .Where(MayRelay)
                .OrderBy(a => !string.IsNullOrEmpty(establishedAccountID) && a.AccountID == establishedAccountID ? 0 : 1)
                .ThenBy(a => string.Equals(a.CreatedBy, "klives", StringComparison.OrdinalIgnoreCase) ? 0
                    : string.Equals(a.CreatedBy, "KliveAgent", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
                .ThenBy(a => a.CreatedAt)
                .ToList();
        }

        private static bool MayRelay(RegisteredAccount account) =>
            account.Status == AccountStatus.Active && RelayServiceKeys.Contains(account.ServiceKey, StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The account ID to keep as the established relay after <paramref name="sentThrough"/> took a
        /// message. An established relay that may still be used keeps its place: it can refuse one
        /// message for that message's own sake (a bad recipient, its content, a daily quota), and the
        /// account that then took it must not get everyone's later mail.
        /// </summary>
        public static string? EstablishedRelay(string? establishedAccountID, RegisteredAccount? established, RelaySettings sentThrough) =>
            string.IsNullOrEmpty(sentThrough.AccountID) || (established != null && MayRelay(established))
                ? establishedAccountID : sentThrough.AccountID;

        /// <summary>
        /// The relay to send through and the ones to fall back to, with their credentials. Others are
        /// read only when one is needed, because reading an account marks it as used by the owner.
        /// </summary>
        public static (RelaySettings? First, IEnumerable<RelaySettings> Others) ResolveRelays(
            AccountRegistryStore store, string? pinnedAccountID, string? establishedAccountID, string? preferredFrom, string? owner)
        {
            string pinned = (pinnedAccountID ?? "").Trim();
            var candidates = OrderRelayCandidates(store.List(), pinned, establishedAccountID);
            if (pinned.Length > 0 && candidates.Count == 0)
                throw new InvalidOperationException("The outbound relay pinned in OmniSettings (KliveMailRelayAccountID) is missing from the account registry or not Active. Klives must pin another account or clear the setting.");

            // Only our own address may stand in for a relay account that names no sender.
            string? fallbackFrom = IsOwnDomain(preferredFrom) ? preferredFrom!.Trim() : null;
            RelaySettings? Settings(RegisteredAccount account)
            {
                // By account ID: a replacement often has the service and the login ("apikey") of the
                // Banned account it replaces, so an {account:service/username/field} reference is ambiguous.
                var settings = FromAccount(account, field => store.GetDecryptedSecret(account.AccountID, field), fallbackFrom);
                if (settings == null) return null;
                try
                {
                    store.TouchUsed(account.AccountID);
                    if (!string.IsNullOrWhiteSpace(owner)) store.AddOwner(account.AccountID, owner);
                }
                catch { /* only a record of the use: a registry file that is busy must not stop the send */ }
                return settings;
            }
            for (int i = 0; i < candidates.Count; i++)
                if (Settings(candidates[i]) is { } first)
                    return (first, candidates.Skip(i + 1).Select(Settings).OfType<RelaySettings>());
            return (null, Enumerable.Empty<RelaySettings>());
        }

        /// <summary>
        /// For a named provider only its own SMTP hosts are used: an account filed as "sendgrid" with
        /// a host somewhere else would hand every message and the provider's key to that host.
        /// "smtp" names no provider, so its host is whatever the account says.
        /// </summary>
        internal static bool IsProviderHost(string serviceKey, string host)
        {
            string h = host.Trim().TrimEnd('.');
            return ProviderDomains.TryGetValue(serviceKey, out var domains) && domains.Any(domain =>
                h.Equals(domain, StringComparison.OrdinalIgnoreCase)
                || h.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Recipients sent per owner per hour and day, and by everyone per day, over a sliding window.
        /// One shared relay serves every Steward: a looping or misled agent mailing hundreds of
        /// addresses gets that account suspended, and then nobody can send. Answers to people who wrote
        /// in do not count towards any of that: they have an hourly count of their own, which only an
        /// auto-reply loop reaches. Kept in memory, so a restart forgets it; the per-send recipient
        /// cap still holds.
        /// </summary>
        public sealed class OutboundBudget
        {
            private readonly object gate = new();
            private readonly List<Reservation> sent = new();

            /// <summary>One send's recipients, counted from before it is sent so parallel sends cannot pass the limit together.</summary>
            public sealed class Reservation
            {
                internal DateTime At;
                internal string Owner = "";
                internal int Count;
                internal int Replies;
            }

            /// <summary>Gives back a send that certainly reached nobody.</summary>
            public void Release(Reservation? reservation)
            {
                if (reservation == null) return;
                lock (gate) sent.Remove(reservation);
            }

            /// <summary>Records the send and returns null, or returns why it is refused (nothing recorded).</summary>
            public string? TryReserve(string owner, int recipients, DateTime nowUtc, int perOwnerHour, int perOwnerDay, int perDay)
                => TryReserve(owner, recipients, nowUtc, perOwnerHour, perOwnerDay, perDay, out _);

            /// <summary><paramref name="recipients"/> are the people mailed out of the blue; <paramref name="replies"/> those who wrote in first.</summary>
            public string? TryReserve(string owner, int recipients, DateTime nowUtc, int perOwnerHour, int perOwnerDay, int perDay, out Reservation? reservation, int replies = 0)
            {
                reservation = null;
                lock (gate)
                {
                    sent.RemoveAll(s => nowUtc - s.At >= TimeSpan.FromDays(1));
                    string? refused = null;
                    DateTime? fitsAt = nowUtc;
                    int tooManyFor = 0;
                    void Check(int limit, TimeSpan window, int adding, Func<Reservation, bool> counts, Func<Reservation, int> size, Func<int, string> why)
                    {
                        if (limit <= 0 || adding <= 0) return;
                        var counted = sent.Where(s => counts(s) && size(s) > 0 && nowUtc - s.At < window).OrderBy(s => s.At).ToList();
                        int used = counted.Sum(size);
                        int over = used + adding - limit;
                        if (over <= 0) return;
                        refused ??= why(used);
                        if (adding > limit)
                        {
                            fitsAt = null;
                            tooManyFor = tooManyFor == 0 ? limit : Math.Min(tooManyFor, limit);
                            return;
                        }
                        // The oldest sends leave the window first; it works again once enough of them have.
                        foreach (var s in counted)
                            if ((over -= size(s)) <= 0)
                            {
                                if (s.At + window > fitsAt) fitsAt = s.At + window;
                                return;
                            }
                    }
                    var hour = TimeSpan.FromHours(1);
                    var day = TimeSpan.FromDays(1);
                    Check(perOwnerHour, hour, recipients, s => s.Owner == owner, s => s.Count, used =>
                        $"Outbound mail limit: {used} recipient(s) already mailed in the last hour by this sender, and at most {perOwnerHour} are allowed per hour.");
                    Check(perOwnerHour, hour, replies, s => s.Owner == owner, s => s.Replies, used =>
                        $"Outbound mail limit: {used} replies already sent in the last hour by this sender, and at most {perOwnerHour} are allowed per hour.");
                    Check(perOwnerDay, day, recipients, s => s.Owner == owner, s => s.Count, used =>
                        $"Outbound mail limit: {used} recipient(s) already mailed in the last 24 hours by this sender, and at most {perOwnerDay} are allowed per day.");
                    Check(perDay, day, recipients, _ => true, s => s.Count, used =>
                        $"Outbound mail limit: KliveMail has mailed {used} recipient(s) in the last 24 hours, and at most {perDay} are allowed per day across everyone sharing the relay.");
                    if (refused != null)
                        return refused + (fitsAt is { } at
                            ? $" Nothing was sent. Sending works again at {CeilingToMinute(at):yyyy-MM-dd'T'HH:mm'Z'}: schedule this send for then and carry on with other work. Answers to people who wrote to the sending mailbox do not count towards the daily limits."
                            : $" Nothing was sent. This one send has more recipients than the limit allows; split it into sends of at most {tooManyFor}.");
                    reservation = new Reservation { At = nowUtc, Owner = owner, Count = recipients, Replies = replies };
                    sent.Add(reservation);
                    return null;
                }
            }

            private static DateTime CeilingToMinute(DateTime t)
                => new((t.Ticks + TimeSpan.TicksPerMinute - 1) / TimeSpan.TicksPerMinute * TimeSpan.TicksPerMinute, DateTimeKind.Utc);
        }

        /// <summary>A send held back by <see cref="OutboundBudget"/>: the relay is fine and nothing was sent.</summary>
        public sealed class OutboundLimitException : InvalidOperationException
        {
            public OutboundLimitException(string message) : base(message) { }
        }

        /// <summary>Splits a comma/semicolon/whitespace separated recipient list.</summary>
        public static List<string> ParseRecipients(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
            return raw.Split(new[] { ',', ';', '\n', '\r', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim().Trim('<', '>'))
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Assembles relay settings from one registry account. Host/port may be stored as secrets,
        /// as plaintext notes, or be implied by the provider; the username defaults to the
        /// account's own username and the sender address to its email.
        /// </summary>
        public static RelaySettings? FromAccount(
            RegisteredAccount account, Func<string, string?> readSecret, string? fallbackFrom)
        {
            string serviceKey = (account.ServiceKey ?? "").ToLowerInvariant();
            var wellKnown = WellKnownRelay(serviceKey);

            string host = FirstNonEmpty(readSecret("host"), readSecret("smtpHost"), readSecret("server"),
                ValueFromNotes(account.Notes, "host"), wellKnown?.Host);
            string ignoredHost = "";
            if (wellKnown is { } provider && !IsProviderHost(serviceKey, host)) (ignoredHost, host) = (host, provider.Host);
            string password = FirstNonEmpty(readSecret("password"), readSecret("apiKey"), readSecret("api_key"),
                readSecret("key"), readSecret("token"), readSecret("smtpPassword"));
            string username = FirstNonEmpty(readSecret("username"), readSecret("user"), readSecret("login"),
                ValueFromNotes(account.Notes, "username"), account.Username, wellKnown?.Username);
            string from = FirstNonEmpty(readSecret("from"), ValueFromNotes(account.Notes, "from"),
                account.Email, fallbackFrom);
            string portText = FirstNonEmpty(readSecret("port"), readSecret("smtpPort"),
                ValueFromNotes(account.Notes, "port"), wellKnown?.Port.ToString());

            if (host.Length == 0 || password.Length == 0 || !IsValidAddress(from)) return null;
            if (!int.TryParse(portText, out int port) || port <= 0 || port > 65535) port = 587;
            return new RelaySettings(host, port, username, password, from.Trim(), serviceKey, account.AccountID ?? "", ignoredHost);
        }

        /// <summary>The message an agent gets when no relay is registered. It must be enough to fix
        /// the situation without a human, because sending mail is core project work.</summary>
        public const string NoRelayConfiguredMessage =
            "KliveMail can receive but cannot send yet: no outbound relay is registered. Fix it yourself — " +
            "sign up for any free transactional-mail provider (Brevo, Resend, SendGrid, Mailjet all have free " +
            "tiers), verify the sender using a @klive.dev mailbox you create with klivemail op:create_mailbox, " +
            "then store it with account op:register — service 'smtp' (or the provider's name), username = the " +
            "SMTP login, email = the verified From address, and secrets { host, port, password }. Every project " +
            "shares it from then on. Until then, do not claim any email has been sent.";

        /// <summary>
        /// A send that certainly reached nobody: no relay accepted the message. Anything less certain
        /// (a connection lost midway, a timeout, some recipients accepted) is never reported as this,
        /// because sending again could then mail people twice.
        /// </summary>
        public sealed class NothingSentException : Exception
        {
            /// <summary>The relay refused or could not be reached, so another may do; false when the
            /// message itself could not be put together (an attachment that does not open).</summary>
            public bool RelayAtFault { get; }
            public NothingSentException(string message, Exception inner, bool relayAtFault) : base(message, inner) => RelayAtFault = relayAtFault;
        }

        /// <summary>Whether a failed send is certain to have been accepted for none of its recipients.</summary>
        internal static bool AcceptedNothing(Exception ex, int recipients)
        {
            // SmtpClient refuses to go on when every recipient was refused; with some refused it still
            // sends to the others and then throws this.
            if (ex is SmtpFailedRecipientsException several) return several.InnerExceptions.Length >= recipients;
            if (ex is SmtpFailedRecipientException) return recipients <= 1;
            if (ex is SmtpException smtp)
            {
                // A 4xx or 5xx reply at any step, the end of DATA included, means the message was not taken.
                if ((int)smtp.StatusCode >= 400) return true;
                // No reply code: a relay with no STARTTLS is given up on before anything is sent.
                if (smtp.InnerException == null) return smtp.Message.Contains("secure connection", StringComparison.OrdinalIgnoreCase);
                ex = smtp.InnerException;
            }
            // Only connecting throws a bare SocketException (a connection lost later is an IOException),
            // and only the TLS handshake throws an AuthenticationException.
            return ex is System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException;
        }

        /// <summary>
        /// Sends through the first relay that takes the message, moving on only when the one before it
        /// certainly accepted nothing. If none took it the reserved recipients are given back: a relay
        /// that refuses logins must not use up an agent's limit while it repairs the relay.
        /// </summary>
        internal static async Task<(RelaySettings Relay, string Outcome)> DeliverAsync(
            IEnumerable<RelaySettings> relays, Func<RelaySettings, Task<string>> send,
            OutboundBudget budget, OutboundBudget.Reservation? reservation, Func<string, Task> notice)
        {
            NothingSentException? last = null;
            var failures = new List<string>();
            foreach (var relay in relays)
            {
                if (last != null) await notice($"KliveMail: {last.Message} Trying the next registered relay, {relay.Host}.");
                try { return (relay, await send(relay)); }
                catch (NothingSentException ex)
                {
                    last = ex;
                    failures.Add(ex.Message);
                    if (!ex.RelayAtFault) break;
                }
            }
            budget.Release(reservation);
            throw new NothingSentException(string.Join(" ", failures) + " Nothing was sent.", last?.InnerException ?? new InvalidOperationException("No relay to try."), last?.RelayAtFault ?? true);
        }

        public static async Task<string> SendAsync(
            RelaySettings relay, string from, IReadOnlyList<string> to, IReadOnlyList<string> cc,
            string subject, string body, bool isHtml, IReadOnlyList<string> attachments,
            string? replyTo, CancellationToken ct)
        {
            using var message = new MailMessage();
            var opened = new List<FileStream>();
            bool handedOver = false;
            try
            {
                message.From = new MailAddress(from);
                message.Subject = subject;
                message.Body = body;
                message.IsBodyHtml = isHtml;
                foreach (string address in to) message.To.Add(address);
                foreach (string address in cc) message.CC.Add(address);
                if (IsValidAddress(replyTo)) message.ReplyToList.Add(new MailAddress(replyTo!.Trim()));

                foreach (string path in attachments)
                {
                    var stream = File.OpenRead(path);
                    opened.Add(stream);
                    message.Attachments.Add(new Attachment(stream, Path.GetFileName(path)));
                }

                using var client = new SmtpClient(relay.Host, relay.Port)
                {
                    EnableSsl = true,
                    DeliveryMethod = SmtpDeliveryMethod.Network,
                    Timeout = 60_000,
                    Credentials = string.IsNullOrWhiteSpace(relay.Username)
                        ? new NetworkCredential(from, relay.Password)
                        : new NetworkCredential(relay.Username, relay.Password),
                };
                handedOver = true;
                using (ct.Register(() => { try { client.SendAsyncCancel(); } catch { } }))
                    await client.SendMailAsync(message, ct);
            }
            catch (Exception ex) when (!handedOver)
            {
                throw new NothingSentException($"The message could not be put together: {ex.Message}", ex, relayAtFault: false);
            }
            catch (Exception ex) when (AcceptedNothing(ex, to.Count + cc.Count))
            {
                string reason = ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message;
                string ignored = relay.IgnoredHost.Length == 0 ? ""
                    : $" (the account names the host {relay.IgnoredHost}, which is not one of {relay.ServiceKey}'s, so {relay.Host} was used)";
                throw new NothingSentException($"The {relay.ServiceKey} relay {relay.Host} did not take the message{ignored}: {reason}", ex, relayAtFault: true);
            }
            finally
            {
                foreach (var stream in opened) { try { stream.Dispose(); } catch { } }
            }

            return $"Sent to {string.Join(", ", to)}"
                + (cc.Count > 0 ? $" (cc {string.Join(", ", cc)})" : "")
                + $" from {from} via {relay.Host}"
                + (attachments.Count > 0 ? $" with {attachments.Count} attachment(s)" : "")
                + ". Delivery was accepted by the relay; a bounce would arrive back in the sending mailbox.";
        }

        private static string FirstNonEmpty(params string?[] candidates)
        {
            foreach (string? candidate in candidates)
                if (!string.IsNullOrWhiteSpace(candidate)) return candidate.Trim();
            return "";
        }

        /// <summary>Agents habitually record connection details as "host=... port=..." in notes.</summary>
        internal static string? ValueFromNotes(string? notes, string key)
        {
            if (string.IsNullOrWhiteSpace(notes)) return null;
            var match = Regex.Match(notes, $@"\b{Regex.Escape(key)}\s*[:=]\s*([^\s,;]+)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[1].Value : null;
        }
    }
}
