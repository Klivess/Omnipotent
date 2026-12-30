using System.Collections.Concurrent;

namespace Omnipotent.Services.Demiurge.Containers;

/// <summary>
/// Which agent computers run a background command right now. Such a computer looks idle, since nothing touches its
/// screen or terminal, and must not be put to sleep or made room with: that would end the command.
/// </summary>
public static class ComputerBackgroundJobs
{
    // Container → job → since when it runs and when it counts as gone, whatever happens to the one that should report its end.
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, (DateTime Since, DateTime Until)>> jobs = new(StringComparer.Ordinal);

    /// <summary>Whether a background command runs in this computer. Cheap: no Docker call and no disk.</summary>
    public static bool IsRunning(string? containerID) => IsRunning(containerID, DateTime.UtcNow);

    internal static bool IsRunning(string? containerID, DateTime now) =>
        containerID != null && jobs.TryGetValue(containerID, out var running) && running.Any(job => job.Value.Until > now);

    /// <summary>Since when each command that runs in this computer has been running.</summary>
    public static IReadOnlyList<DateTime> RunningSince(string containerID)
    {
        if (!jobs.TryGetValue(containerID, out var running)) return Array.Empty<DateTime>();
        var now = DateTime.UtcNow;
        return running.Values.Where(job => job.Until > now).Select(job => job.Since).ToList();
    }

    internal static void Begin(string containerID, string jobID, DateTime until, DateTime? since = null) =>
        jobs.GetOrAdd(containerID, _ => new(StringComparer.Ordinal))[jobID] = (since ?? DateTime.UtcNow, until);

    /// <summary>The computer was removed.</summary>
    internal static void Forget(string containerID) => jobs.TryRemove(containerID, out _);

    internal static void End(string containerID, string jobID)
    {
        if (jobs.TryGetValue(containerID, out var running)) running.TryRemove(jobID, out _);
    }
}
