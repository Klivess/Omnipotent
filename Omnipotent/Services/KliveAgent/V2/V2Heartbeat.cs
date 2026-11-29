namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// Re-sends what a v2 run is doing every few seconds while one step waits (a model call, a long script, a
/// slow route), with how long it has waited: "running run_csharp — 1 min 14 s". The page is never silent, and
/// the stall watchdog (5 min without progress) sees a live run instead of cancelling a healthy 10-minute
/// script. v1 went silent for 3 h 29 min on "Then check and tell me". It stops beating once the run is past
/// its own deadline, so a run that truly hangs is still caught by the watchdog.
/// </summary>
internal sealed class V2Heartbeat : IDisposable
{
    private readonly Action<string, string> send;
    private readonly TimeSpan every;
    private readonly DateTime stopAfterUtc;
    private readonly Timer? timer;
    private readonly object gate = new();
    private string phase = "running";
    private string? note;
    private DateTime sinceUtc, lastSentUtc;
    private int disposed;

    public V2Heartbeat(Action<string, string> send, TimeSpan every, DateTime stopAfterUtc, bool startTimer = true, DateTime? nowUtc = null)
    {
        this.send = send;
        this.every = every;
        this.stopAfterUtc = stopAfterUtc;
        sinceUtc = lastSentUtc = nowUtc ?? DateTime.UtcNow;
        if (startTimer) timer = new Timer(_ => Tick(DateTime.UtcNow), null, every, every);
    }

    /// <summary>The run reported something: a new phase restarts the wait clock; any report resets the beat.</summary>
    public void Saw(string phase, string? note, DateTime nowUtc)
    {
        lock (gate)
        {
            if (!string.Equals(phase, this.phase, StringComparison.Ordinal) || !string.Equals(note, this.note, StringComparison.Ordinal))
            {
                this.phase = phase;
                this.note = note;
                sinceUtc = nowUtc;
            }
            lastSentUtc = nowUtc;
        }
    }

    /// <summary>Sends a beat if nothing was reported for a beat's length; returns the line it sent.</summary>
    internal string? Tick(DateTime nowUtc)
    {
        string p, line;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0 || nowUtc > stopAfterUtc) return null;
            if (nowUtc - lastSentUtc < every - TimeSpan.FromMilliseconds(250)) return null;
            p = phase;
            line = Line(note, nowUtc - sinceUtc);
            lastSentUtc = nowUtc;
        }
        try { send(p, line); } catch { /* a broken listener never stops the run */ }
        return line;
    }

    internal static string Line(string? note, TimeSpan waited)
    {
        string what = string.IsNullOrWhiteSpace(note) ? "working" : note.Trim().TrimEnd('…', '.', ' ');
        return $"{what} — {KliveAgentV2Engine.FormatElapsed(waited)}";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 0) timer?.Dispose();
    }
}
