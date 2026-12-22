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

/// <summary>A test that starts real Windows programs (cmd.exe, PowerShell).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Runs real Windows host shells.";
    }
}
