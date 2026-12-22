namespace Omnipotent.Tests;

/// <summary>A fact that needs Windows (DPAPI, NTFS paths): reported as skipped elsewhere, never as passed.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    internal const string Reason = "Runs only on Windows (DPAPI and Windows paths).";

    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = Reason;
    }
}

/// <summary>The <see cref="WindowsFactAttribute"/> for theories.</summary>
public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = WindowsFactAttribute.Reason;
    }
}
