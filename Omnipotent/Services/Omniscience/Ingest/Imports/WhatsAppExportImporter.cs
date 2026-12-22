using Omnipotent.Services.Omniscience.Domain;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Omnipotent.Services.Omniscience.Ingest.Imports
{
    /// <summary>
    /// Imports WhatsApp chat exports (Export Chat → without media → _chat.txt).
    /// Handles both export dialects:
    ///   iOS:     [12/05/2024, 14:23:11] Name: message
    ///   Android: 12/05/2024, 14:23 - Name: message
    /// Continuation lines append to the previous message. Senders have no stable ids in
    /// exports, so identities are keyed by name slug; message ids are deterministic
    /// hashes so re-importing the same export is a no-op (pipeline dedupe).
    /// Dates are parsed day-first (dd/MM/yyyy — UK convention) in the phone's local time, taken
    /// to be OmniscienceWhatsAppTimeZone (default Europe/London), and stored as UTC.
    /// </summary>
    public class WhatsAppExportImporter
    {
        private static readonly Regex IosLine = new(
            @"^\[(?<date>\d{1,2}/\d{1,2}/\d{2,4}),\s*(?<time>\d{1,2}:\d{2}(?::\d{2})?)\]\s*(?<name>[^:]+):\s?(?<text>.*)$",
            RegexOptions.Compiled);
        private static readonly Regex AndroidLine = new(
            @"^(?<date>\d{1,2}/\d{1,2}/\d{2,4}),\s*(?<time>\d{1,2}:\d{2}(?::\d{2})?)\s*-\s*(?<name>[^:]+):\s?(?<text>.*)$",
            RegexOptions.Compiled);
        private static readonly string[] DateFormats =
        {
            "d/M/yyyy H:mm:ss", "d/M/yyyy H:mm", "d/M/yy H:mm:ss", "d/M/yy H:mm",
        };

        // iOS calls every export "_chat.txt"; "_chat 2.txt" and "_chat (1).txt" are the same name after a copy.
        private static readonly Regex NamelessExport = new(@"^_chat[\s_\-]*\(?\d*\)?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private const string DefaultTimeZone = "Europe/London";

        private readonly Omniscience service;
        private readonly IngestPipeline pipeline;

        public WhatsAppExportImporter(Omniscience service, IngestPipeline pipeline)
        {
            this.service = service;
            this.pipeline = pipeline;
        }

        public async Task<int> ImportAsync(string txtPath, CancellationToken ct)
        {
            var parsed = Parse(File.ReadLines(txtPath), ct);
            if (parsed.Count == 0) throw new InvalidDataException("No parseable WhatsApp messages found.");
            var senders = parsed.Select(p => p.Sender).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string kind = senders.Count > 2 ? "group_dm" : "dm";
            var (channelId, chatName, legacyChannel) = IdentifyChat(txtPath, parsed);
            var zone = await ResolveTimeZoneAsync();
            // Exports with no name of their own used to share one conversation. What came in that way keeps its
            // place, so importing such a file again still adds nothing.
            var alreadyImported = legacyChannel == null ? null : LoadMessageIds("whatsapp:" + legacyChannel);

            int imported = 0;
            foreach (var (localTime, sender, text) in parsed)
            {
                ct.ThrowIfCancellationRequested();
                string content = text.ToString().Trim();
                if (content.Length == 0 || content is "<Media omitted>" or "image omitted" or "video omitted") continue;
                if (alreadyImported?.Contains(DeterministicId(legacyChannel!, localTime, sender, content)) == true) continue;

                var hm = new HarvestedMessage
                {
                    Platform = "whatsapp",
                    // Hashed from the time as written in the file, so ids survive a change of time zone.
                    PlatformMessageId = DeterministicId(channelId, localTime, sender, content),
                    SentAt = ToUtc(localTime, zone),
                    Content = content,
                    ConversationKind = kind,
                    ChannelId = channelId,
                    ChannelTitle = chatName,
                    Author = new HarvestedIdentity
                    {
                        Platform = "whatsapp",
                        PlatformUserId = "wa-" + Slug(sender),
                        Username = sender,
                        DisplayName = sender,
                    },
                };
                try
                {
                    await pipeline.IngestAsync(hm, ct);
                    imported++;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _ = service.ServiceLogError(ex, "[Omniscience] WhatsApp message ingest failed"); }
            }
            return imported;
        }

        /// <summary>
        /// Which conversation an export belongs to. A named file is its chat's name. A nameless one is told apart
        /// by what is in it: a two-person chat by its two people, anything else by its first message. For those,
        /// LegacyChannel is the conversation the file name alone used to give.
        /// </summary>
        internal static (string ChannelId, string Title, string? LegacyChannel) IdentifyChat(string path,
            IReadOnlyList<(DateTime LocalTime, string Sender, StringBuilder Text)> parsed)
        {
            string file = Path.GetFileNameWithoutExtension(path).Trim();
            string name = file.Replace("WhatsApp Chat with ", "", StringComparison.OrdinalIgnoreCase).Replace("_chat", "").Trim();
            string byName = "wa-" + Slug(name.Length == 0 ? "whatsapp-import" : name);
            if (!NamelessExport.IsMatch(file) && Slug(name).Length > 0) return (byName, name, null);

            var senders = parsed.Select(p => p.Sender).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var first = parsed[0];
            string key = senders.Count == 2
                ? "pair|" + string.Join("|", senders.Select(s => s.ToLowerInvariant()).OrderBy(s => s, StringComparer.Ordinal))
                : $"first|{first.LocalTime.Ticks}|{first.Sender}|{first.Text}";
            string title = string.Join(", ", senders.Take(3)) + (senders.Count > 3 ? $" and {senders.Count - 3} more" : "");
            return ("wa-export-" + Hash(key)[..16], title, byName);
        }

        /// <summary>Lines into discrete messages (continuations fold in), with times as the phone wrote them.</summary>
        internal static List<(DateTime LocalTime, string Sender, StringBuilder Text)> Parse(IEnumerable<string> lines, CancellationToken ct)
        {
            var parsed = new List<(DateTime LocalTime, string Sender, StringBuilder Text)>();
            foreach (var line in lines)
            {
                ct.ThrowIfCancellationRequested();
                string clean = line.TrimStart('‎', '‏', '﻿'); // strip LTR/RTL marks
                var match = IosLine.Match(clean);
                if (!match.Success) match = AndroidLine.Match(clean);
                if (match.Success && TryParseDate(match.Groups["date"].Value, match.Groups["time"].Value, out var sentAt))
                {
                    string sender = match.Groups["name"].Value.Trim();
                    string text = match.Groups["text"].Value;
                    if (sender.Length is 0 or > 60) continue;
                    parsed.Add((sentAt, sender, new StringBuilder(text)));
                }
                else if (parsed.Count > 0)
                {
                    parsed[^1].Text.AppendLine().Append(clean); // continuation of the previous message
                }
            }
            return parsed;
        }

        private async Task<TimeZoneInfo> ResolveTimeZoneAsync()
        {
            string id = await service.GetStringOmniSetting("OmniscienceWhatsAppTimeZone", DefaultTimeZone);
            if (string.IsNullOrWhiteSpace(id)) id = DefaultTimeZone;
            // An unknown zone fails the import (the file waits in failed/) rather than storing wrong times.
            return TimeZoneInfo.FindSystemTimeZoneById(id.Trim());
        }

        internal static DateTime ToUtc(DateTime localTime, TimeZoneInfo zone)
        {
            localTime = DateTime.SpecifyKind(localTime, DateTimeKind.Unspecified);
            if (zone.IsInvalidTime(localTime)) localTime = localTime.AddHours(1); // inside the skipped spring hour
            return TimeZoneInfo.ConvertTimeToUtc(localTime, zone);
        }

        private HashSet<string> LoadMessageIds(string conversationId)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            using var conn = service.Db.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT platform_message_id FROM messages WHERE conversation_id=$c";
            cmd.Parameters.AddWithValue("$c", conversationId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }

        private static bool TryParseDate(string date, string time, out DateTime result)
        {
            string combined = date + " " + time;
            foreach (var fmt in DateFormats)
                if (DateTime.TryParseExact(combined, fmt, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out result))
                    return true;
            result = default;
            return false;
        }

        private static string Slug(string s) =>
            new string(s.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');

        // Deterministic per-message id → re-imports dedupe via the normal pipeline path.
        internal static string DeterministicId(string channelId, DateTime localTime, string sender, string content) =>
            Hash(channelId + "|" + localTime.Ticks + "|" + sender + "|" + content[..Math.Min(content.Length, 80)])[..32];

        private static string Hash(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }
}
