namespace Omnipotent.Services.Demiurge.Containers;

/// <summary>
/// Which agent computers run a background command right now. Such a computer looks idle, since nothing touches its
/// screen or terminal, and putting it to sleep would end the command: <see cref="ComputerSlots"/> says for how long
/// that keeps it from others.
/// </summary>
public static class ComputerBackgroundJobs
{
    // Container → job → since when it runs and when it counts as gone, whatever happens to the one that should report its end.
    private static readonly Dictionary<string, Dictionary<string, (DateTime Since, DateTime Until)>> jobs = new(StringComparer.Ordinal);

    /// <summary>Whether a background command runs in this computer. Cheap: no Docker call and no disk.</summary>
    public static bool IsRunning(string? containerID) => IsRunning(containerID, DateTime.UtcNow);

    internal static bool IsRunning(string? containerID, DateTime now) => containerID != null && RunningSince(containerID, now).Count > 0;

    /// <summary>Since when each command that runs in this computer has been running.</summary>
    public static IReadOnlyList<DateTime> RunningSince(string containerID) => RunningSince(containerID, DateTime.UtcNow);

    private static IReadOnlyList<DateTime> RunningSince(string containerID, DateTime now)
    {
        lock (jobs)
            return jobs.TryGetValue(containerID, out var running)
                ? running.Values.Where(job => job.Until > now).Select(job => job.Since).ToList() : Array.Empty<DateTime>();
    }

    internal static void Begin(string containerID, string jobID, DateTime until, DateTime? since = null)
    {
        lock (jobs)
        {
            if (!jobs.TryGetValue(containerID, out var running)) jobs[containerID] = running = new(StringComparer.Ordinal);
            running[jobID] = (since ?? DateTime.UtcNow, until);
        }
    }

    internal static void End(string containerID, string jobID)
    {
        lock (jobs)
            if (jobs.TryGetValue(containerID, out var running) && running.Remove(jobID) && running.Count == 0) jobs.Remove(containerID);
    }

    /// <summary>The computer was removed.</summary>
    internal static void Forget(string containerID) { lock (jobs) jobs.Remove(containerID); }
}
