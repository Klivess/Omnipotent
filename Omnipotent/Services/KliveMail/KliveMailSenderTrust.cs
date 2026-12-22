using Omnipotent.Services.KliveMail.Models;

namespace Omnipotent.Services.KliveMail
{
    /// <summary>
    /// What the tools that wait for a mail do with the sender verdict: mail whose domain is confirmed
    /// comes first, and any other match is held back only briefly, in case the real one is on its way.
    /// It is always returned in the end, labelled: a real code must never be waited for in vain.
    /// </summary>
    internal static class KliveMailSenderTrust
    {
        /// <summary>SPF or DKIM confirms the From domain.</summary>
        internal const string Pass = "pass";
        /// <summary>The domain's own records say this mail is not from it.</summary>
        internal const string Fail = "fail";
        /// <summary>The domain publishes nothing to check against.</summary>
        internal const string None = "none";
        /// <summary>The check could not be done. No verdict at all means the same: it is still running, or the mail predates it.</summary>
        internal const string Unknown = "unknown";

        /// <summary>How old an unconfirmed mail must be before a wait returns it (the check itself takes at most 10 s).</summary>
        internal static readonly TimeSpan Hold = TimeSpan.FromSeconds(20);

        /// <summary>3: the domain named by the sender filter is confirmed; 2: some domain is; 1: not checked; 0: the check failed.</summary>
        internal static int Rank(MessageSummary mail, string? senderFilter)
        {
            if (mail.SenderCheck != Pass) return mail.SenderCheck == Fail ? 0 : 1;
            return IsNamedSite(mail.FromAddress, senderFilter) ? 3 : 2;
        }

        // A filter that names no domain ("no-reply@") is met by any confirmed one.
        private static bool IsNamedSite(string fromAddress, string? senderFilter)
        {
            string site = (senderFilter ?? "").Trim();
            site = site[(site.LastIndexOf('@') + 1)..];
            return site.Length == 0 || (KliveMailDomains.HostOf(fromAddress) is { } host && KliveMailDomains.IsOnSite(host, site));
        }

        /// <summary>The match to return: the best confirmed, then the newest.</summary>
        internal static MessageSummary? Best(IEnumerable<MessageSummary> matches, string? senderFilter)
            => matches.OrderByDescending(m => Rank(m, senderFilter)).ThenByDescending(m => m.ReceivedUtc).FirstOrDefault();

        /// <summary>Whether to return the best match now. Not while a newer one that could still replace it is
        /// being checked: after "resend code" the older, confirmed mail holds a code that no longer works.</summary>
        internal static bool Ready(MessageSummary best, IEnumerable<MessageSummary> matches, string? senderFilter, DateTime nowUtc)
        {
            int rank = Rank(best, senderFilter);
            if (rank < 3 && nowUtc - best.ReceivedUtc < Hold) return false;
            return !matches.Any(m => m.SenderCheck == null && m.ReceivedUtc > best.ReceivedUtc && nowUtc - m.ReceivedUtc < Hold
                && (rank < 3 || IsNamedSite(m.FromAddress, senderFilter)));
        }

        /// <summary>One line for the agent. It holds nothing the sender wrote but a domain name.</summary>
        internal static string Describe(string? verdict, string fromAddress, string? senderFilter = null) => verdict switch
        {
            Pass => $"Sender verified: SPF or DKIM confirms this mail came from {KliveMailDomains.HostOf(fromAddress) ?? "its domain"}."
                + (IsNamedSite(fromAddress, senderFilter) ? "" : " That is not clearly the site you filtered for, so check that it is the right one."),
            Fail => "SENDER CHECK FAILED: SPF and DKIM do not confirm the From address, so it may be forged.",
            None => "Sender not verified: its domain publishes nothing to check the From address against.",
            _ => "Sender not verified: the From address has not been checked, or the check could not be done.",
        };

        /// <summary>The same for a list row.</summary>
        internal static string Tag(string? verdict) => verdict switch
        {
            Pass => "sender verified",
            Fail => "SENDER CHECK FAILED",
            _ => "sender not verified",
        };
    }
}
