namespace Omnipotent.Tests
{
    /// <summary>A fact that writes the website's e2e fixtures: skipped until the variable names the output folder.</summary>
    public sealed class FixtureExportFactAttribute : FactAttribute
    {
        public FixtureExportFactAttribute(string variable, string folder)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                Skip = $"Fixture export; set {variable}=<website>/tests/e2e/fixtures/{folder}.";
        }
    }

    public static class FixtureFolder
    {
        /// <summary>
        /// Empties an export's output folder, old files and all. Only a folder called fixtures/&lt;name&gt; is touched:
        /// a mis-set variable (the website's root, say) must not cost anyone that folder.
        /// </summary>
        public static string Recreate(string output, string name)
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
            if (!string.Equals(Path.GetFileName(full), name, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(Path.GetFileName(Path.GetDirectoryName(full)), "fixtures", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"'{full}' is not a fixtures{Path.DirectorySeparatorChar}{name} folder, so it was not cleared. Name the website's tests/e2e/fixtures/{name}.");
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
            Directory.CreateDirectory(full);
            return full;
        }
    }
}
