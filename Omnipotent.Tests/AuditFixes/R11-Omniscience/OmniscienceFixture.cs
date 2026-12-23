using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceCapture;

namespace Omnipotent.Tests.AuditFixes.R11Omniscience;

/// <summary>A migrated, empty capture database in a temp file, with short seeding helpers.</summary>
public abstract class OmniscienceFixture : IDisposable
{
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omniscience_r11_" + Guid.NewGuid().ToString("N") + ".db");
    protected readonly OmniscienceDb Db;

    protected OmniscienceFixture()
    {
        Db = new OmniscienceDb(dbPath);
        Db.Migrate();
    }

    /// <summary>A person with one identity: person "x" gets identity "id-x" and platform user "u-x".</summary>
    protected void Person(string id, string tier = "archive", string? displayName = null) => Exec(
        @"INSERT INTO persons(person_id, display_name, created_at, updated_at, tier) VALUES($p,$d,0,0,$t);
          INSERT INTO platform_identities(identity_id, person_id, platform, platform_user_id, platform_username) VALUES('id-'||$p,$p,'discord','u-'||$p,'user-'||$p);",
        ("$p", id), ("$d", displayName ?? id), ("$t", tier));

    protected void Conversation(string id, string kind = "dm", string? guild = null) => Exec(
        "INSERT INTO conversations(conversation_id, platform, kind, channel_id, guild_name) VALUES($c,'discord',$k,$c,$g)",
        ("$c", id), ("$k", kind), ("$g", (object?)guild ?? DBNull.Value));

    protected void Message(string id, string conversation, string person, long sentAt, string content = "hello") => Exec(
        @"INSERT INTO messages(message_id, platform, platform_message_id, conversation_id, author_identity_id, sent_at, captured_at, content)
          VALUES($m,'discord',$m,$c,'id-'||$p,$t,$t,$x)",
        ("$m", id), ("$c", conversation), ("$p", person), ("$t", sentAt), ("$x", content));

    protected void Exec(string sql, params (string Name, object Value)[] args)
    {
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    protected long Number(string sql) => Convert.ToInt64(Scalar(sql));

    protected object? Scalar(string sql)
    {
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    protected List<string> Column(string sql)
    {
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dbPath);
        foreach (var file in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            try { File.Delete(file); } catch { }
    }
}
