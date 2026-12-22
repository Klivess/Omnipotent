using System.Buffers;
using System.Text.RegularExpressions;
using MimeKit;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveMail.Models;
using Omnipotent.Services.KliveMail.Persistence;
using SmtpServer;
using SmtpServer.Protocol;
using SmtpServer.Storage;

namespace Omnipotent.Services.KliveMail.Smtp
{
    // Receives the raw DATA buffer for each accepted message, parses it with MimeKit, and persists
    // one row per @klive.dev envelope recipient (catch-all). Attachments are written to disk once
    // per message and shared by its rows.
    public sealed class KliveMailMessageStore : MessageStore
    {
        private readonly KliveMail service;
        private readonly KliveMailRepository repo;

        private readonly string? attachmentsRoot;

        /// <summary>At most this many attachments are kept per message; each costs a file and one row per recipient.</summary>
        internal const int MaxAttachments = 100;
        // Header text is repeated in every recipient's row and in the search index, and a header may be
        // as long as the message, so what is stored of it is bounded (real ones are far shorter).
        internal const int MaxHeaderChars = 1000;
        private const int MaxSubjectChars = 4000;
        private const int MaxReferencesChars = 16_000;

        /// <summary>Free space on the mail volume below which nothing is stored: anyone can mail port 25,
        /// and that volume also holds every other service's data. Mail already stored is never deleted.</summary>
        internal Func<Task<long>> MinFreeBytes { get; init; } = () => Task.FromResult(DefaultMinFreeBytes);
        internal const long DefaultMinFreeBytes = 2L * 1024 * 1024 * 1024;
        /// <summary>Checks who really sent a stored message; without one, mail is stored unchecked.</summary>
        internal KliveMailSenderCheck? SenderCheck { get; init; }
        /// <summary>Free bytes on the volume that holds the given folder, or null when it cannot be read.</summary>
        internal Func<string, long?> FreeBytes { get; init; } = ReadFreeBytes;

        public KliveMailMessageStore(KliveMail service, KliveMailRepository repo, string? attachmentsRoot = null)
        {
            this.service = service;
            this.repo = repo;
            this.attachmentsRoot = attachmentsRoot;
        }

        /// <summary>
        /// 451: the store failed (disk, SQLite busy, I/O), so the sender keeps the message and tries
        /// again later. This used to answer 554, which senders take as final and bounce, so a
        /// sign-in code was lost to a passing database error.
        /// </summary>
        internal static readonly SmtpResponse TryAgainLater = new((SmtpReplyCode)451, "Temporary local error, please try again later");

        /// <summary>452: the volume is nearly full; the sender keeps the message and retries for days.</summary>
        internal static readonly SmtpResponse StorageLow = new((SmtpReplyCode)452, "Insufficient system storage, please try again later");

        private string AttachmentsRoot => attachmentsRoot ?? OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveMailAttachmentsDirectory);

        private static long? ReadFreeBytes(string folder)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder)) ?? folder).AvailableFreeSpace; }
            catch { return null; }
        }

        private async Task<bool> HasRoomAsync()
        {
            if (FreeBytes(AttachmentsRoot) is not long free) return true;
            long floor = await MinFreeBytes();
            if (free >= floor) return true;
            await service.StorageLowAsync(free, floor);
            return false;
        }

        public override async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
        {
            MimeMessage message;
            try
            {
                if (!await HasRoomAsync()) return StorageLow;
                // Parsed straight from the received buffer: no second copy of the whole message.
                await using var raw = new SequenceStream(buffer);
                message = await MimeMessage.LoadAsync(raw, cancellationToken);
            }
            catch (Exception ex) when (ex is FormatException or ParseException)
            {
                await service.LogStoreError(ex);
                // The same bytes would fail the same way on every retry.
                return SmtpResponse.TransactionFailed;
            }
            catch (Exception ex)
            {
                await service.LogStoreError(ex);
                return TryAgainLater;
            }

            string? attachmentsDir = null;
            try
            {
                long rawSize = buffer.Length;

                // Envelope recipients (RCPT TO) that are @klive.dev.
                var recipients = transaction.To
                    .Select(m => ($"{m.User}@{m.Host}").ToLowerInvariant())
                    .Where(a => a.EndsWith("@" + KliveMailRepository.MailDomain, StringComparison.OrdinalIgnoreCase))
                    .Distinct()
                    .ToList();

                // Fall back to header To, then a catch-all bucket, so nothing is silently lost.
                if (recipients.Count == 0)
                {
                    recipients = message.To.Mailboxes
                        .Select(m => m.Address.ToLowerInvariant())
                        .Where(a => a.EndsWith("@" + KliveMailRepository.MailDomain, StringComparison.OrdinalIgnoreCase))
                        .Distinct()
                        .ToList();
                }
                if (recipients.Count == 0)
                    recipients.Add("catchall@" + KliveMailRepository.MailDomain);
                // Every recipient is a stored copy; the mailbox filter already holds RCPT TO to this.
                if (recipients.Count > KliveMailMailboxFilter.MaxRecipientsPerMessage)
                    recipients = recipients.Take(KliveMailMailboxFilter.MaxRecipientsPerMessage).ToList();

                var fromMb = message.From.Mailboxes.FirstOrDefault();
                string fromAddress = (fromMb?.Address
                    ?? (transaction.From != null ? $"{transaction.From.User}@{transaction.From.Host}" : "unknown@unknown")).ToLowerInvariant();
                fromAddress = Clip(fromAddress, MaxHeaderChars)!;
                string? fromName = Clip(fromMb?.Name, MaxHeaderChars);

                string threadId = Clip(DeriveThreadId(message), MaxHeaderChars)!;
                // MimeKit decodes these again on every read; the rows share one copy, stored once.
                string? bodyText = message.TextBody;
                string? bodyHtml = message.HtmlBody;
                string? subject = Clip(message.Subject, MaxSubjectChars);
                string? references = message.References is { Count: > 0 } refs ? Clip(string.Join(' ', refs), MaxReferencesChars) : null;

                // Attachments are decoded and written once per message; every recipient's row points
                // at the same files (they used to be written again for each recipient).
                string firstId = Guid.NewGuid().ToString("N");
                attachmentsDir = Path.Combine(AttachmentsRoot, firstId);
                var files = await SaveAttachmentsAsync(message, attachmentsDir, cancellationToken);

                var rows = new List<StoredMessage>(recipients.Count);
                foreach (var rcpt in recipients)
                {
                    var stored = new StoredMessage
                    {
                        Id = rows.Count == 0 ? firstId : Guid.NewGuid().ToString("N"),
                        ToAddress = rcpt,
                        FromAddress = fromAddress,
                        FromName = fromName,
                        Subject = subject,
                        DateUtc = message.Date != default ? message.Date.UtcDateTime : (DateTime?)null,
                        ReceivedUtc = DateTime.UtcNow,
                        MessageId = Clip(message.MessageId, MaxHeaderChars),
                        InReplyTo = Clip(message.InReplyTo, MaxHeaderChars),
                        ReferencesRaw = references,
                        ThreadId = threadId,
                        BodyText = bodyText,
                        BodyHtml = bodyHtml,
                        RawSize = rawSize
                    };

                    stored.Attachments = files.Select(f => new StoredAttachment
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        MessageId = stored.Id,
                        FileName = f.FileName,
                        ContentType = f.ContentType,
                        SizeBytes = f.SizeBytes,
                        StoragePath = f.StoragePath,
                        IsInline = f.IsInline,
                        ContentId = f.ContentId
                    }).ToList();
                    // Images the HTML shows inline are kept so the page can draw them, but a logo is
                    // not an attachment: the paperclip means a file somebody sent.
                    stored.HasAttachments = stored.Attachments.Any(a => !a.IsInline);
                    rows.Add(stored);
                }

                // All recipients in one transaction: a retry after a failure stores none twice.
                await repo.InsertMessagesAsync(rows, cancellationToken);
                attachmentsDir = null;

                // Notify observers (e.g. the Projects stimulus bus) that mail arrived. The mail is
                // stored now: nothing after this may turn the reply into a retry and a duplicate.
                foreach (var stored in rows)
                    service.RaiseMailStored(stored);
                StartSenderCheck(message, rawSize, context, transaction.From, rows.Select(r => r.Id).ToList());
                try { await service.NotifyMailReceived(recipients, fromAddress, subject ?? "(no subject)"); }
                catch { }
                return SmtpResponse.Ok;
            }
            catch (Exception ex)
            {
                await service.LogStoreError(ex);
                return TryAgainLater;
            }
            finally
            {
                // Nothing was stored: the files written for it would be orphans, and the retry writes its own.
                if (attachmentsDir != null)
                    try { if (Directory.Exists(attachmentsDir)) Directory.Delete(attachmentsDir, recursive: true); } catch { }
            }
        }

        /// <summary>Runs on its own, after the message is stored and read out: a slow DNS server holds up
        /// neither the reply to the sender nor the mail. The tools that wait for mail allow for it.</summary>
        private void StartSenderCheck(MimeMessage message, long size, ISessionContext context, SmtpServer.Mail.IMailbox? envelopeFrom, List<string> ids)
        {
            if (SenderCheck == null) return;
            var client = context.Properties.TryGetValue(SmtpServer.Net.EndpointListener.RemoteEndPointKey, out var remote)
                ? (remote as System.Net.IPEndPoint)?.Address : null;
            string? sender = string.IsNullOrEmpty(envelopeFrom?.Host) ? null : $"{envelopeFrom.User}@{envelopeFrom.Host}";
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await SenderCheck.CheckAsync(message, size, client, sender);
                    await repo.SetSenderCheckAsync(ids, result.Verdict, Clip(result.Detail, MaxHeaderChars)!);
                }
                catch (Exception ex) { await service.LogSenderCheckErrorAsync(ex); }
            });
        }

        private static string? Clip(string? text, int max) => text != null && text.Length > max ? text[..max] : text;

        private static string DeriveThreadId(MimeMessage message)
        {
            if (message.References != null && message.References.Count > 0)
                return message.References[0];
            if (!string.IsNullOrEmpty(message.InReplyTo))
                return message.InReplyTo;
            if (!string.IsNullOrEmpty(message.MessageId))
                return message.MessageId;

            var subj = (message.Subject ?? "").Trim();
            subj = Regex.Replace(subj, "^(?:(?:re|fwd|fw)\\s*:\\s*)+", "", RegexOptions.IgnoreCase).Trim();
            return string.IsNullOrEmpty(subj) ? Guid.NewGuid().ToString("N") : "subj:" + subj.ToLowerInvariant();
        }

        /// <summary>At most this many inline images are kept per message, each at most this size.</summary>
        internal const int MaxInlineImages = 30;
        internal const long MaxInlineImageBytes = 5 * 1024 * 1024;
        /// <summary>Each image part is searched for in the whole HTML, so only this many are looked at.</summary>
        private const int MaxInlineCandidates = 300;

        /// <summary>
        /// The parts worth keeping: the attachments (the first <see cref="MaxAttachments"/>), plus the images the HTML body draws by Content-ID
        /// ("cid:"). MimeKit's <c>Attachments</c> lists only parts marked as attachments, so inline
        /// images were dropped on arrival and those mails rendered with broken pictures (one sampled
        /// live newsletter referenced 4 of them, 139 KB, none stored).
        /// </summary>
        internal static List<(MimeEntity Entity, bool Inline)> PartsToKeep(MimeMessage message)
        {
            var parts = message.Attachments.Take(MaxAttachments)
                .Select(e => (Entity: e, Inline: e.ContentDisposition?.Disposition == ContentDisposition.Inline))
                .ToList();
            string html = message.HtmlBody ?? "";
            if (html.IndexOf("cid:", StringComparison.OrdinalIgnoreCase) < 0) return parts;
            int inline = 0, looked = 0;
            foreach (var part in message.BodyParts.OfType<MimePart>())
            {
                if (inline >= MaxInlineImages || looked >= MaxInlineCandidates) break;
                if (part.IsAttachment || string.IsNullOrEmpty(part.ContentId)) continue;
                if (!part.ContentType.MediaType.Equals("image", StringComparison.OrdinalIgnoreCase)) continue;
                looked++;
                if (parts.Any(p => ReferenceEquals(p.Entity, part))) continue;
                if (html.IndexOf("cid:" + part.ContentId, StringComparison.OrdinalIgnoreCase) < 0) continue;
                parts.Add((part, true));
                inline++;
            }
            return parts;
        }

        /// <summary>
        /// Writes the parts worth keeping into the message's folder. A storage failure (disk full, I/O,
        /// cancelled) is thrown, so the sender is told to retry: skipping the part would store the
        /// message without a file its sender thinks arrived. Only a part whose own content cannot be
        /// decoded is skipped.
        /// </summary>
        internal async Task<List<StoredAttachment>> SaveAttachmentsAsync(MimeMessage message, string attachmentsDir, CancellationToken ct)
        {
            var result = new List<StoredAttachment>();
            int offered = message.Attachments.Count();
            if (offered > MaxAttachments) await service.LogAttachmentsDroppedAsync(offered, MaxAttachments);

            foreach (var (entity, isInline) in PartsToKeep(message))
            {
                string? storagePath = null;
                try
                {
                    string? contentId = (entity as MimePart)?.ContentId ?? (entity as MessagePart)?.ContentId;
                    string? fileName;
                    string? contentType;

                    if (entity is MimePart mp)
                    {
                        fileName = mp.FileName;
                        contentType = mp.ContentType?.MimeType;
                    }
                    else
                    {
                        fileName = entity.ContentDisposition?.FileName;
                        contentType = entity.ContentType?.MimeType;
                    }

                    if (string.IsNullOrWhiteSpace(fileName))
                        fileName = $"attachment-{Guid.NewGuid():N}";
                    fileName = SanitizeFileName(fileName);

                    Directory.CreateDirectory(attachmentsDir);
                    var attId = Guid.NewGuid().ToString("N");
                    storagePath = Path.Combine(attachmentsDir, attId + "_" + fileName);

                    await using (var fs = File.Create(storagePath))
                    {
                        // A part with no content at all is an empty file.
                        if (entity is MimePart mimePart)
                            await (mimePart.Content?.DecodeToAsync(fs, ct) ?? Task.CompletedTask);
                        else if (entity is MessagePart msgPart)
                            await msgPart.Message.WriteToAsync(fs, ct);
                    }
                    if (isInline && new FileInfo(storagePath).Length > MaxInlineImageBytes)
                    {
                        File.Delete(storagePath);
                        continue;
                    }

                    result.Add(new StoredAttachment
                    {
                        Id = attId,
                        FileName = fileName,
                        ContentType = Clip(contentType, MaxHeaderChars) ?? "application/octet-stream",
                        SizeBytes = new FileInfo(storagePath).Length,
                        StoragePath = storagePath,
                        IsInline = isInline,
                        ContentId = Clip(contentId, MaxHeaderChars)
                    });
                }
                catch (Exception ex) when (ex is not (IOException or UnauthorizedAccessException or OperationCanceledException))
                {
                    if (storagePath != null) File.Delete(storagePath);
                    await service.LogStoreError(ex);
                }
            }
            return result;
        }

        private static string SanitizeFileName(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            if (name.Length > 180) name = name.Substring(name.Length - 180);
            return name;
        }
    }

    /// <summary>A read-only, seekable stream over the DATA buffer, which stays valid for the length of SaveAsync.</summary>
    internal sealed class SequenceStream : Stream
    {
        private readonly ReadOnlySequence<byte> sequence;
        private long position;

        public SequenceStream(ReadOnlySequence<byte> sequence) { this.sequence = sequence; }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => sequence.Length;
        public override long Position
        {
            get => position;
            set => position = Math.Clamp(value, 0, sequence.Length);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long left = sequence.Length - position;
            if (left <= 0 || buffer.Length == 0) return 0;
            int n = (int)Math.Min(buffer.Length, left);
            sequence.Slice(position, n).CopyTo(buffer);
            position += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => new(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                _ => sequence.Length + offset,
            };
            return position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
