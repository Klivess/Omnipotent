using System.Collections;
using System.Reflection;
using Microsoft.Data.Sqlite;

namespace Omnipotent.Tests;

/// <summary>
/// Closes the pooled connections of the databases a test made, so their files can be deleted or opened cold.
/// SqliteConnection.ClearAllPools() empties the pools of every test running at that moment as well, and can
/// close a connection another test is just opening ("Cannot access a disposed object ... sqlite3").
/// </summary>
internal static class TestSqlitePools
{
    /// <summary>Clears the pools of the database at <paramref name="path"/>, or of every database under it when it is a folder.</summary>
    public static void ClearUnder(string path)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        foreach (string connectionString in KnownConnectionStrings())
        {
            string source = new SqliteConnectionStringBuilder(connectionString).DataSource;
            if (source.Length == 0 || source.StartsWith(':') || source.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) continue;
            string file = Path.GetFullPath(source);
            if (!file.Equals(root, StringComparison.OrdinalIgnoreCase)
                && !file.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
            using var connection = new SqliteConnection(connectionString);
            SqliteConnection.ClearPool(connection);
        }
    }

    // The library has no public list of its pools, and one file can have several: a pool belongs to one connection string.
    private static List<string> KnownConnectionStrings()
    {
        const BindingFlags any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var type = typeof(SqliteConnection).Assembly.GetType("Microsoft.Data.Sqlite.SqliteConnectionFactory", throwOnError: true)!;
        object factory = type.GetField("Instance", any)?.GetValue(null) ?? throw Changed("Instance");
        var gate = type.GetField("_lock", any)?.GetValue(factory) as ReaderWriterLockSlim ?? throw Changed("_lock");
        var field = type.GetField("_poolGroups", any) ?? throw Changed("_poolGroups");
        gate.EnterReadLock();
        try { return ((field.GetValue(factory) as IDictionary) ?? throw Changed("_poolGroups")).Keys.Cast<string>().ToList(); }
        finally { gate.ExitReadLock(); }
    }

    private static InvalidOperationException Changed(string member) =>
        new($"Microsoft.Data.Sqlite no longer has SqliteConnectionFactory.{member}: update TestSqlitePools to the new version.");
}
