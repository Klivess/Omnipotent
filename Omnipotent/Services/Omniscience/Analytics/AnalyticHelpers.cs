using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Threading;

namespace Omnipotent.Services.Omniscience.Analytics
{
    /// <summary>Lightweight projection of a message used by analytic modules.</summary>
    public class AnalyticMessage
    {
        public string MessageId = "";
        public string ConversationId = "";
        public string AuthorIdentityId = "";
        public DateTime SentAt;
        public string Content = "";
        // Conversational context, used for facet splits (people behave differently per room).
        public string ConversationKind = "";
        public string? GuildId;
        public string? GuildName;
    }

    public static class AnalyticHelpers
    {
        /// <summary>Resolves all identity_ids belonging to a person (including merged-in identities).</summary>
        public static List<string> GetPersonIdentityIds(SqliteConnection conn, string personId)
        {
            var ids = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT identity_id FROM platform_identities
                WHERE person_id=$p
                   OR person_id IN (SELECT person_id FROM persons WHERE merged_into_person_id=$p)";
            cmd.Parameters.AddWithValue("$p", personId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }

        /// <summary>
        /// Resolves the person's raw platform user ids (e.g. Discord snowflakes). Event
        /// tables (presence, reactions, voice, typing) are keyed by these rather than
        /// identity_id because events can arrive before an identity row exists.
        /// </summary>
        public static List<string> GetPersonPlatformUserIds(SqliteConnection conn, string personId)
        {
            var ids = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT platform_user_id FROM platform_identities
                WHERE person_id=$p
                   OR person_id IN (SELECT person_id FROM persons WHERE merged_into_person_id=$p)";
            cmd.Parameters.AddWithValue("$p", personId);
            using var r = cmd.ExecuteReader();
            while (r.Read()) ids.Add(r.GetString(0));
            return ids;
        }

        /// <summary>Builds a named-parameter IN clause and binds the values.</summary>
        public static string BindInClause(Microsoft.Data.Sqlite.SqliteCommand cmd, string prefix, List<string> values)
        {
            var names = new List<string>(values.Count);
            for (int i = 0; i < values.Count; i++)
            {
                string p = "$" + prefix + i;
                names.Add(p);
                cmd.Parameters.AddWithValue(p, values[i]);
            }
            return string.Join(",", names);
        }

        /// <summary>
        /// Loads messages authored by any identity belonging to <paramref name="personId"/>. Within an
        /// analytics run the full list is read once and shared by every module: do not modify it.
        /// </summary>
        public static List<AnalyticMessage> LoadMessages(SqliteConnection conn, string personId, int? limit = null)
        {
            var scope = limit.HasValue ? null : AnalyticRunScope.For(personId);
            if (scope?.Messages != null) return scope.Messages;

            var ids = GetPersonIdentityIds(conn, personId);
            var list = new List<AnalyticMessage>();
            if (ids.Count == 0) return list;

            // Microsoft.Data.Sqlite requires named parameters; positional '?' bindings
            // are not supported and raise "Must add values for the following parameters".
            var paramNames = new List<string>(ids.Count);
            for (int i = 0; i < ids.Count; i++) paramNames.Add("$i" + i);
            string inClause = string.Join(",", paramNames);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $@"SELECT m.message_id, m.conversation_id, m.author_identity_id, m.sent_at, m.content,
                       c.kind, c.guild_id, c.guild_name
                FROM messages m LEFT JOIN conversations c ON m.conversation_id = c.conversation_id
                WHERE m.author_identity_id IN ({inClause})
                ORDER BY m.sent_at ASC" + (limit.HasValue ? $" LIMIT {limit.Value}" : "");
            for (int i = 0; i < ids.Count; i++) cmd.Parameters.AddWithValue(paramNames[i], ids[i]);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new AnalyticMessage
                {
                    MessageId = r.GetString(0),
                    ConversationId = r.GetString(1),
                    AuthorIdentityId = r.GetString(2),
                    SentAt = DateTimeOffset.FromUnixTimeMilliseconds(r.GetInt64(3)).UtcDateTime,
                    Content = r.IsDBNull(4) ? "" : r.GetString(4),
                    ConversationKind = r.IsDBNull(5) ? "" : r.GetString(5),
                    GuildId = r.IsDBNull(6) ? null : r.GetString(6),
                    GuildName = r.IsDBNull(7) ? null : r.GetString(7),
                });
            }
            if (scope != null) scope.Messages = list;
            return list;
        }

        /// <summary>
        /// The person's messages, conversation by conversation and oldest first, each with its
        /// direct neighbours. Reads only those neighbours (two seeks on idx_msg_conv_time per
        /// message), never the rest of a large channel. Shared within an analytics run.
        /// </summary>
        public static List<PersonTurn> LoadTurns(SqliteConnection conn, string personId, CancellationToken ct = default)
        {
            var scope = AnalyticRunScope.For(personId);
            if (scope?.Turns != null) return scope.Turns;

            var ids = GetPersonIdentityIds(conn, personId);
            var list = new List<PersonTurn>();
            if (ids.Count == 0) return list;

            var own = new HashSet<string>(ids);
            using var cmd = conn.CreateCommand();
            string inClause = BindInClause(cmd, "i", ids);
            // rowid breaks ties between messages with the same sent_at, as the index itself does.
            cmd.CommandText = $@"SELECT o.conversation_id, o.sent_at,
                       p.author_identity_id, p.sent_at, n.author_identity_id, n.sent_at,
                       c.kind, c.guild_id, c.guild_name
                FROM (
                    SELECT m.rowid AS rid, m.conversation_id, m.sent_at,
                        (SELECT b.rowid FROM messages b
                            WHERE b.conversation_id = m.conversation_id AND (b.sent_at, b.rowid) < (m.sent_at, m.rowid)
                            ORDER BY b.sent_at DESC, b.rowid DESC LIMIT 1) AS previous_rowid,
                        (SELECT a.rowid FROM messages a
                            WHERE a.conversation_id = m.conversation_id AND (a.sent_at, a.rowid) > (m.sent_at, m.rowid)
                            ORDER BY a.sent_at ASC, a.rowid ASC LIMIT 1) AS next_rowid
                    FROM messages m WHERE m.author_identity_id IN ({inClause})
                ) o
                LEFT JOIN messages p ON p.rowid = o.previous_rowid
                LEFT JOIN messages n ON n.rowid = o.next_rowid
                LEFT JOIN conversations c ON c.conversation_id = o.conversation_id
                ORDER BY o.conversation_id, o.sent_at, o.rid";
            string conversationId = "", facet = "";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if ((list.Count & 1023) == 0) ct.ThrowIfCancellationRequested();
                if (r.GetString(0) is var id && id != conversationId)
                {
                    conversationId = id;
                    facet = (r.IsDBNull(6) ? "" : r.GetString(6)) switch
                    {
                        "dm" => "dm",
                        "group_dm" => "group_dm",
                        _ => "server:" + (r.IsDBNull(8) ? (r.IsDBNull(7) ? "unknown" : r.GetString(7)) : r.GetString(8)),
                    };
                }
                list.Add(new PersonTurn(conversationId, facet, r.GetInt64(1),
                    r.IsDBNull(3) ? null : r.GetInt64(3), !r.IsDBNull(2) && own.Contains(r.GetString(2)),
                    r.IsDBNull(5) ? null : r.GetInt64(5), !r.IsDBNull(4) && own.Contains(r.GetString(4))));
            }
            if (scope != null) scope.Turns = list;
            return list;
        }
    }
}
