namespace Omnipotent.Tests.AuditFixes.P103;

/// <summary>A test that starts a Windows program or calls a Windows API: skipped on any other system.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Needs Windows.";
    }
}
