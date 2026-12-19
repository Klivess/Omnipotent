using Omnipotent.Services.KliveMail.Persistence;
using SmtpServer;
using SmtpServer.Mail;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace Omnipotent.Services.KliveMail.Smtp
{
    // Catch-all for @klive.dev: accept any local part, reject other domains (we never relay).
    // Bounds what one transaction can cost: a SIZE over the limit is refused at MAIL FROM, and
    // recipients past MaxRecipientsPerMessage get 452, which tells the sender to send them again
    // in a later transaction (RFC 5321 4.5.3.1.10). Each recipient is a stored copy of the message.
    public sealed class KliveMailMailboxFilter : IMailboxFilter
    {
        public const int MaxRecipientsPerMessage = 20;
        private const string RecipientCountKey = "klivemail.rcpt-count";

        public Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox @from, int size, CancellationToken cancellationToken)
        {
            if (size > KliveMail.MaxMessageBytes)
                throw new SmtpResponseException(SmtpResponse.SizeLimitExceeded);
            // MAIL FROM opens every transaction, so the recipient count starts again here.
            context.Properties[RecipientCountKey] = 0;
            return Task.FromResult(true);
        }

        public Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox @from, CancellationToken cancellationToken)
        {
            if (!string.Equals(to.Host, KliveMailRepository.MailDomain, StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(false);
            int accepted = context.Properties.TryGetValue(RecipientCountKey, out var held) && held is int n ? n : 0;
            if (accepted >= MaxRecipientsPerMessage)
                throw new SmtpResponseException(new SmtpResponse((SmtpReplyCode)452, "Too many recipients, send the rest in another message"));
            context.Properties[RecipientCountKey] = accepted + 1;
            return Task.FromResult(true);
        }
    }
}
