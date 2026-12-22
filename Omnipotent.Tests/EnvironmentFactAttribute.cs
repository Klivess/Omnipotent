namespace Omnipotent.Tests;

/// <summary>A dev tool or benchmark that runs only when its environment variable is set, and is reported
/// as skipped (not passed) on every other run.</summary>
public sealed class EnvironmentFactAttribute : FactAttribute
{
    public EnvironmentFactAttribute(string variable, string purpose)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
            Skip = $"Set {variable} to {purpose}.";
    }
}
