using System.Security.Cryptography;
using System.Text;

namespace Omnipotent.Services.Demiurge;

/// <summary>Machine-owned progress classification for renewable work slices. Continuation is
/// earned by a novel successful observation/action or a typed durable progress event, never by
/// merely spending turns or varying failed calls.</summary>
public static class StewardWorkProgress
{
    private static readonly string[] FailureMarkers =
    {
        "tool_argument_error", "unsupported", "unavailable", "failed:", " failure", " error:",
        "timed out", "permission denied", "not found", "no such", "requires approval", "blocked:",
        "provide '", "provide the ", "can't run", "cannot run", "not available", "is not running",
        "nothing exists", "no file at", "no message with id", "no verification code", "planning phase",
        "no output", "not ready", "not sent", "no approved", "does not exist", "unknown tool",
        "already open", "prohibited", "duplicate council blocked", "limit for this wake reached",
        "daily council limit reached", "was not recorded", "was not sent",
        "desktop_interaction_required", "tool_cancelled", "tool_execution_failed", "work_slice_rollover",
        StewardToolCallJournal.InterruptedResultPrefix,
    };

    public static bool IsProductiveResult(string resultText, IReadOnlyCollection<string>? artifactIDs = null)
    {
        if (artifactIDs?.Count > 0) return true;
        if (string.IsNullOrWhiteSpace(resultText)) return false;
        string text = resultText.Trim();
        return !FailureMarkers.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    public static string Fingerprint(string toolName, string normalizedArgumentsJson, string resultText,
        IReadOnlyCollection<string>? artifactIDs = null)
    {
        string material = toolName + "\n" + normalizedArgumentsJson + "\n" + resultText.Trim() + "\n" +
            string.Join(",", artifactIDs ?? Array.Empty<string>());
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    public static bool RecordIfNovel(StewardRuntimeStateStore runtime, string stewardID, string actorID,
        string toolName, string normalizedArgumentsJson, CommanderToolResult result) =>
        SuccessOf(actorID, toolName, normalizedArgumentsJson, result) is { } success
            && runtime.TryRecordNovelSuccessfulAction(stewardID, actorID, success).Applied;

    /// <summary>
    /// <see cref="RecordIfNovel"/> and the durable attempt ledger in one save of the runtime state.
    /// <paramref name="attemptSummary"/> null leaves the ledger alone; <paramref name="attemptOutcome"/> is the
    /// text the ledger keeps. The warning is for an intent that failed again after failing repeatedly. The
    /// ledger is advisory: no failure in it costs the success or reaches the caller.
    /// </summary>
    public static (bool Novel, string? RepeatWarning) RecordOutcome(StewardRuntimeStateStore runtime, string stewardID,
        string actorID, string toolName, string normalizedArgumentsJson, CommanderToolResult result,
        string? attemptSummary, string? attemptOutcome, string? wakeID)
    {
        StewardToolAttempt? attempt = null;
        try
        {
            if (attemptSummary != null)
                attempt = new(StewardAttemptKey.For(toolName, normalizedArgumentsJson), toolName, attemptSummary,
                    result.Succeeded, attemptOutcome, wakeID, actorID);
        }
        catch { }
        var (novel, previous) = runtime.RecordToolOutcome(stewardID, actorID,
            SuccessOf(actorID, toolName, normalizedArgumentsJson, result), attempt);
        try
        {
            return (novel, StewardAttemptWarning.ShouldWarn(previous, result.Succeeded, toolName)
                ? StewardAttemptWarning.Render(previous!) : null);
        }
        catch { return (novel, null); }
    }

    /// <summary>The record of a successful, productive result; null for any other.</summary>
    private static StewardActionCheckpoint? SuccessOf(string actorID, string toolName, string normalizedArgumentsJson,
        CommanderToolResult result)
    {
        if (!result.Succeeded) return null;
        if (!IsProductiveResult(result.ResultText, result.ArtifactIDs)) return null;
        string fingerprint = Fingerprint(toolName, normalizedArgumentsJson, result.ResultText, result.ArtifactIDs);
        return new StewardActionCheckpoint
        {
            ActionID = fingerprint,
            Kind = "tool-result",
            Summary = $"{actorID} completed {toolName}: {Clip(result.ResultText, 800)}",
            ToolName = toolName,
            Fingerprint = fingerprint,
            RecordedBy = actorID,
            Evidence = result.ArtifactIDs.Select(id => new StewardEvidenceReference
            {
                Kind = StewardEvidenceKind.Artifact,
                Reference = id,
            }).ToList(),
        };
    }

    private static string Clip(string text, int max) =>
        string.IsNullOrWhiteSpace(text) ? "(successful result contained no text)" :
        text.Length <= max ? text.Trim() : Data_Handling.UnicodeText.Prefix(text, max).TrimEnd() + "…";
}
