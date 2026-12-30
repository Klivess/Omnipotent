namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Describes why a renewable model context should roll over. A boundary is evaluated after a
/// model response, but it never invalidates tool calls already returned by that response: those
/// calls belong to the current, fully observed turn and must be executed and journalled before
/// the session is closed.
/// </summary>
public static class StewardWorkSliceBoundary
{
    /// <summary>A work-slice resume is consumed by any wake that gets past the boundary. Its
    /// outcome does not matter: retaining it after a deferred/failed/cancelled wake injects stale
    /// rollover instructions into the next seed. One written during this wake is for the next one.</summary>
    public static bool ShouldClearConsumedResume(bool endedAtWorkSlice, StewardResumeAction? resume, StewardResumeAction? atStart) =>
        !endedAtWorkSlice && resume?.Kind == "work-slice" && resume.ActionID == atStart?.ActionID;

    /// <summary>For messages that were in a conversation which ended before the model answered them.</summary>
    internal static string NotReadYet(IEnumerable<string> messages) =>
        "These arrived just before your last conversation ended, and you have not read or answered them yet:\n"
        + string.Join("\n", messages.Select(message => "- " + Clip(message, 4000)));

    /// <summary>A context boundary is never a completion condition. Once its wake was committed
    /// successfully, the active assignment continues even when no action in that particular slice
    /// happened to satisfy the progress classifier.</summary>
    public static bool ShouldContinueAssignment(bool endedAtWorkSlice, bool wakeCompleted) =>
        endedAtWorkSlice && wakeCompleted;

    /// <summary>
    /// Whether a worker that reported a checkpoint and kept its assignment (WORK_STATUS: CONTINUING,
    /// or any terminal status on a standing mission) should roll straight into a fresh wake instead of
    /// waiting for the heartbeat.
    ///
    /// Gated on productive work in the slice just finished, which is what stops this from becoming a
    /// spin loop: <c>StewardWorkProgress.RecordIfNovel</c> only counts NOVEL actions, so an agent
    /// repeating itself scores zero, drops out of immediate continuation, and falls back to the
    /// heartbeat's geometric backoff. An agent genuinely making progress never has to sit out a
    /// 20-minute quiet period to carry on.
    /// </summary>
    public static bool ShouldContinueOpenAssignment(bool assignmentStaysOpen, bool wakeCompleted, int productiveActions) =>
        assignmentStaysOpen && wakeCompleted && productiveActions > 0;

    /// <summary>Whether a configured tool-call boundary has been reached. A zero limit explicitly
    /// disables this boundary; it must never be interpreted as "zero calls allowed".</summary>
    public static bool IsToolCallLimitReached(int toolCalls, int toolCallLimit) =>
        toolCallLimit > 0 && toolCalls >= toolCallLimit;

    /// <summary>Whether the next model request is the last one permitted by a configured
    /// model-turn boundary. A zero limit explicitly disables this boundary.</summary>
    public static bool IsFinalModelTurn(int modelTurns, int modelTurnLimit) =>
        modelTurnLimit > 0 && modelTurns >= modelTurnLimit - 1;

    /// <summary>Provider prompt usage is the whole current request, so the live context is this
    /// turn's prompt plus completion. It must never be accumulated across turns (that is billing
    /// usage, not resident context).</summary>
    public static long MeasureLiveContext(int promptTokens, int completionTokens) =>
        Math.Max(0L, promptTokens) + Math.Max(0L, completionTokens);

    public static string? Describe(int toolCalls, int toolCallLimit, int modelTurns, int modelTurnLimit,
        long consumedTokens, long tokenLimit)
    {
        var reasons = new List<string>(3);
        if (IsToolCallLimitReached(toolCalls, toolCallLimit))
            reasons.Add($"tool-call boundary reached ({toolCalls}/{toolCallLimit})");
        if (modelTurnLimit > 0 && modelTurns >= modelTurnLimit)
            reasons.Add($"model-turn boundary reached ({modelTurns}/{modelTurnLimit})");
        if (tokenLimit > 0 && consumedTokens >= tokenLimit)
            reasons.Add($"token boundary reached ({consumedTokens}/{tokenLimit})");
        return reasons.Count == 0 ? null : string.Join("; ", reasons);
    }

    public static string CompletedBatchMessage(string reason, int completedCalls) =>
        $"WORK_SLICE_ROLLOVER: {reason}. The complete returned tool batch ({completedCalls} " +
        $"call{(completedCalls == 1 ? "" : "s")}) was executed and every result was committed before rollover.";

    public static string ResumeSummary(string reason, IEnumerable<string?> toolNames,
        string? lastToolName = null, string? lastResult = null, string? modelStatus = null, StewardHandoverNote? handover = null,
        IReadOnlyCollection<string>? unread = null)
    {
        string batch = string.Join(", ", toolNames.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
        var parts = new List<string>
        {
            "Review the committed results from the completed tool batch" +
            (batch.Length == 0 ? "" : $" ({batch})") +
            " and continue the active assignment now from current external state."
        };
        if (handover?.Text is { } note) parts.Add("What you wrote down for yourself when that conversation was nearly full:\n" + Clip(note, StewardHandoverNote.Kept) + "\n");
        // It went on working after the note, so what it said last is news.
        if (!string.IsNullOrWhiteSpace(modelStatus) && !modelStatus.Contains(StewardHandoverNote.Marker, StringComparison.OrdinalIgnoreCase)
            && !StewardPromptHygiene.ContainsContextBookkeeping(modelStatus))
            parts.Add("Agent's last stated status/plan: " + Clip(modelStatus, 1200));
        if (unread is { Count: > 0 })
            parts.Add(NotReadYet(unread) + "\n");
        if (!string.IsNullOrWhiteSpace(lastResult))
            parts.Add($"Latest committed result{(string.IsNullOrWhiteSpace(lastToolName) ? "" : " from " + lastToolName)}: " +
                Clip(lastResult, 1600));
        return string.Join(" ", parts);
    }

    private static string Clip(string text, int max) =>
        text.Length <= max ? text.Trim() : text[..max].TrimEnd() + "…";
}

/// <summary>
/// What an agent wants its next conversation to know. A conversation used to end without a word at its limit, and the
/// next one had the last result and one sentence to go by. Now it is asked shortly before, while it can still say.
/// </summary>
public sealed class StewardHandoverNote
{
    internal const string Marker = "HANDOVER:";
    /// <summary>In characters, and the agent is told: a note cut short without a word is worse than a shorter one.</summary>
    internal const int Kept = 6000;
    private bool asked;

    public string? Text { get; private set; }

    /// <summary>The question, once, when the conversation has reached 85% of its limit; null otherwise.</summary>
    public string? Ask(long liveTokens, long limit)
    {
        if (asked || limit <= 0 || liveTokens < limit * 0.85) return null;
        asked = true;
        return "NOTE TO SELF NEEDED: this conversation is nearly full. A new one takes over by itself, and your work goes straight on in it, " +
            "but it knows only your brief and what you write down now. In your next message write " + Marker + " followed by what is finished, " +
            "what you were in the middle of, the exact next action, and every detail you would otherwise have to look up again " +
            $"(addresses, file paths, names of buttons, which account, numbers found). Up to {Kept:N0} characters of it are carried over word for word. " +
            "Then keep working in the same message; do not stop, report or wrap up because of this.";
    }

    /// <summary>The conversation was shortened after all and goes on, maybe for hours: a note from before that is old by its end.</summary>
    public void ConversationWasShortened()
    {
        asked = false;
        Text = null;
    }

    /// <summary>Reads an answer of the model after it was asked. What it says last counts.</summary>
    public void Hear(string? response)
    {
        if (!asked || string.IsNullOrWhiteSpace(response)) return;
        int at = response.LastIndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (at >= 0) Text = response[(at + Marker.Length)..].Trim();
        else Text ??= response.Trim(); // it answered without the word
    }
}
