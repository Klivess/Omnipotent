using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using Omnipotent.Data_Handling;

namespace Omnipotent.Tests;

/// <summary>
/// A data folder of this test process's own, deleted when the process ends. Demiurge's stores take their
/// default paths from OmniPaths, so pointing its root here keeps every Steward, event log, digest, gate and
/// queue file a test creates out of bin/SavedData, where they piled up run after run and were shared by
/// test processes running side by side.
/// </summary>
internal static class TestRunData
{
    private const string Prefix = "run-";
    private static readonly string Parent = Path.Combine(Path.GetTempPath(), "omnipotent-tests");

    public static string Root { get; } = Path.Combine(Parent, $"{Prefix}{Environment.ProcessId}-{Guid.NewGuid():N}");

    /// <summary>A path in a folder no other test uses. Nothing is created.</summary>
    public static string NewPath(string fileName) => Path.Combine(Root, Guid.NewGuid().ToString("N"), fileName);

    // A module initializer runs before any test class is constructed, so no store has read its path yet.
    [ModuleInitializer]
    internal static void Initialize()
    {
        DeleteFoldersOfDeadRuns();
        OmniPaths.GlobalPaths.DemiurgeDirectory = Path.Combine(Root, "Demiurge");
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            TestSqlitePools.ClearUnder(Root);
            TryDelete(Root);
        };
    }

    /// <summary>The test host is often killed before ProcessExit is done; the next run clears up after it.</summary>
    private static void DeleteFoldersOfDeadRuns()
    {
        if (!Directory.Exists(Parent)) return;
        foreach (string folder in Directory.EnumerateDirectories(Parent, Prefix + "*"))
        {
            string owner = Path.GetFileName(folder)[Prefix.Length..].Split('-')[0];
            if (int.TryParse(owner, out int pid) && !IsRunning(pid)) TryDelete(folder);
        }
    }

    private static bool IsRunning(int pid)
    {
        try { using var process = Process.GetProcessById(pid); return true; }
        catch (ArgumentException) { return false; }
    }

    private static void TryDelete(string folder)
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
