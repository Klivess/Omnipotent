namespace Omnipotent.Tests;

/// <summary>A fact that needs Windows (DPAPI, NTFS paths): reported as skipped elsewhere, never as passed.</summary>
public sealed class WindowsDpapiFactAttribute : FactAttribute
{
    internal const string Reason = "Runs only on Windows (DPAPI and Windows paths).";

    public WindowsDpapiFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = Reason;
    }
}

/// <summary>The <see cref="WindowsDpapiFactAttribute"/> for theories.</summary>
public sealed class WindowsDpapiTheoryAttribute : TheoryAttribute
{
    public WindowsDpapiTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = WindowsDpapiFactAttribute.Reason;
    }
}
