using Newtonsoft.Json.Linq;

namespace Omnipotent.Tests.AuditFixes.P103;

/// <summary>Waits for a store that saves in the background to have written what a test is about to reload.</summary>
internal static class PersistedJson
{
    /// <summary>Returns once the file at <paramref name="path"/> holds what <paramref name="holds"/> looks for. The time
    /// limit only decides how long a store that never saves takes to fail.</summary>
    internal static async Task WaitForAsync(string path, Func<JObject, bool> holds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!Holds(path, holds))
        {
            Assert.True(DateTime.UtcNow < deadline, $"{path} was never saved with the expected contents (exists: {File.Exists(path)}).");
            await Task.Delay(25);
        }
    }

    private static bool Holds(string path, Func<JObject, bool> holds)
    {
        try
        {
            // Shared for everything, so reading never gets in the way of the store replacing the file.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return holds(JObject.Parse(reader.ReadToEnd()));
        }
        catch (IOException) { return false; } // not there yet
        catch (UnauthorizedAccessException) { return false; } // mid-replace
    }
}
