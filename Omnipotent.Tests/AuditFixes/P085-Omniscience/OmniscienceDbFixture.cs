using Microsoft.Data.Sqlite;
using Omnipotent.Services.OmniscienceCapture;

namespace Omnipotent.Tests.AuditFixes.P085Omniscience;

/// <summary>A migrated v2 Omniscience database in a temp file, with the few inserts these tests need.</summary>
public abstract class OmniscienceDbTest : IDisposable
{
    private readonly string dbPath = Path.Combine(Path.GetTempPath(), "omniscience_p085_" + Guid.NewGuid().ToString("N") + ".db");
    protected readonly OmniscienceDb Db;

    protected OmniscienceDbTest()
    {
        Db = new OmniscienceDb(dbPath);
        Db.Migrate();
    }

    protected void Exec(string sql, params (string Name, object? Value)[] args)
    {
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    protected object? Scalar(string sql)
    {
        using var conn = Db.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    protected void Person(string person, string identity, string? name = null) => Exec(
        @"INSERT INTO persons(person_id,display_name,created_at,updated_at) VALUES($p,$n,0,0);
          INSERT INTO platform_identities(identity_id,person_id,platform,platform_user_id) VALUES($i,$p,'test',$i);",
        ("$p", person), ("$n", name ?? person), ("$i", identity));

    protected void Message(string id, string identity, long sentAt, string? content = "some message text", string conversation = "c1") => Exec(
        @"INSERT INTO messages(message_id,platform,platform_message_id,conversation_id,author_identity_id,sent_at,content,captured_at)
          VALUES($m,'test',$m,$c,$i,$s,$t,0)",
        ("$m", id), ("$c", conversation), ("$i", identity), ("$s", sentAt), ("$t", content));

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(dbPath);
        foreach (var path in new[] { dbPath, dbPath + "-wal", dbPath + "-shm" })
            try { File.Delete(path); } catch (IOException) { }
    }
}
