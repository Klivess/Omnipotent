using System.Security.Cryptography;
using System.Text;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Services.Demiurge;

/// <summary>The part of a tool result the model reads, and where the rest of it is.</summary>
internal readonly record struct FittedOutput(string Text, string? Note)
{
    public override string ToString() => Note == null ? Text : Text + "\n" + Note;
}

/// <summary>
/// An agent's own runtime folder, which its computer mounts at /agent-runtime. The host tools accept the same
/// path, so a file in it has one name wherever the agent opens it.
/// </summary>
internal static class StewardAgentRuntime
{
    internal const string ContainerRoot = "/agent-runtime";

    /// <summary>The folder's name: one per agent, or one for all where they share a computer.</summary>
    internal static string Segment(DesktopAllocationMode allocation, string? agentID) =>
        BrowserProfileHandoff.ProfileSegment(allocation == DesktopAllocationMode.SharedDesktopWithInputLock ? null : agentID);

    internal static string HostPath(string stewardID, string segment, params string[] below) =>
        Path.Combine([StewardWorkspaceLocator.HostRoot(stewardID), ".klive", "agent-runtime", segment, .. below]);

    /// <summary>
    /// Throws when <paramref name="path"/> leads through a link. The agent's computer can write anywhere in its runtime
    /// folder, so a link there could make the host read or write a file of its own.
    /// </summary>
    internal static void EnsureNoLinks(string stewardID, string path)
    {
        string root = Path.GetFullPath(StewardWorkspaceLocator.HostRoot(stewardID));
        for (string? at = Path.GetFullPath(path); at != null && at.Length > root.Length; at = Path.GetDirectoryName(at))
            if ((File.Exists(at) || Directory.Exists(at) || new FileInfo(at).LinkTarget != null)
                && (File.GetAttributes(at) & FileAttributes.ReparsePoint) != 0)
                throw new RuntimeLinkException($"{Path.GetFileName(at)} in the runtime folder is a link.");
    }

    /// <summary>A path the host does not follow. Unlike a file that is in use, it stays so.</summary>
    internal sealed class RuntimeLinkException(string message) : IOException(message);

    /// <summary>/agent-runtime/x as the same file's path in the Steward volume; any other path unchanged.</summary>
    internal static string ToVolumePath(string segment, string path)
    {
        string value = path.Trim().Replace('\\', '/');
        return value == ContainerRoot || value.StartsWith(ContainerRoot + "/", StringComparison.Ordinal)
            ? ".klive/agent-runtime/" + segment + value[ContainerRoot.Length..] : path;
    }
}

/// <summary>
/// Tool output that does not fit the model's context. The agent used to get its beginning only, so the error at
/// the end of a build log was lost and the command ran again with less output. Now it reads the start and the end,
/// and the whole text is a file in its runtime folder.
/// </summary>
internal static class StewardToolOutput
{
    internal const string FolderName = "tool-output";
    /// <summary>What read_file opens at most.</summary>
    internal const int MaxFileBytes = 2 * 1024 * 1024;
    internal const long MaxFolderBytes = 24 * 1024 * 1024;
    internal const int MaxFiles = 60;
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(3);
    private const long DiskReserveBytes = 2L * 1024 * 1024 * 1024;

    /// <summary>
    /// <paramref name="text"/> as it is when it fits. Otherwise its start and end, with the whole of it saved.
    /// Anything that must not reach the disk is masked before this is called.
    /// </summary>
    public static async Task<FittedOutput> FitAsync(string stewardID, string segment, string tool, string? text,
        int maxTokens, CancellationToken ct = default)
    {
        text ??= "";
        if (DemiurgeContextBudget.EstimateTokens(text) <= maxTokens) return new(text, null);
        string size = $"{CountLines(text):N0} lines, {Size(Encoding.UTF8.GetByteCount(text))}";
        string note;
        try
        {
            string name = await SaveAsync(stewardID, segment, tool, text, ct);
            note = $"[Whole output ({size}): {StewardAgentRuntime.ContainerRoot}/{FolderName}/{name}. Read a part of it with read_file startLine/maxLines, "
                + $"search it with grep, or use the same path in your computer's terminal. Kept for {Kept.TotalDays:0} days.]";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            note = $"[The whole output ({size}) could not be saved: {ex.Message} Run it again with less output to see the middle.]";
        }
        return new(StartAndEnd(text, (int)(maxTokens * 4.0) - note.Length), note);
    }

    /// <summary>Stored secrets and credential-looking values replaced. The masking rules have a time limit per text
    /// and leave what they did not get to, so a long text goes through in pieces cut at line ends.</summary>
    internal static string MaskInParts(string text, Func<string?, string?>? mask = null)
    {
        const int Part = 100_000;
        mask ??= part => KliveAgent.KliveAgentSecretMasker.Mask(part);
        string One(string part) { try { return mask(part) ?? part; } catch { return part; } }
        if (text.Length <= Part) return One(text);
        var masked = new StringBuilder(text.Length);
        for (int at = 0; at < text.Length;)
        {
            int end = Math.Min(text.Length, at + Part);
            if (end < text.Length && text.LastIndexOf('\n', end - 1, Part / 2) is var line and >= 0) end = line + 1;
            masked.Append(One(text[at..end]));
            at = end;
        }
        return masked.ToString();
    }

    /// <summary>The first and last part of a text, cut at line ends where one is near.</summary>
    internal static string StartAndEnd(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;
        int half = Math.Max(200, (maxChars - 60) / 2);
        if (text.Length <= half * 2 + 60) return text;
        string start = UnicodeText.Prefix(text, half);
        int lineEnd = start.LastIndexOf('\n');
        if (lineEnd > half * 3 / 4) start = start[..lineEnd];
        int from = text.Length - half;
        if (char.IsLowSurrogate(text[from])) from++;
        int lineStart = text.IndexOf('\n', from, half / 4);
        if (lineStart >= 0) from = lineStart + 1;
        string left = text[start.Length..from];
        return $"{start}\n[... {CountLines(left.Trim('\n')):N0} lines ({Size(Encoding.UTF8.GetByteCount(left))}) not shown ...]\n{text[from..]}";
    }

    private static async Task<string> SaveAsync(string stewardID, string segment, string tool, string text, CancellationToken ct)
    {
        string folder = StewardAgentRuntime.HostPath(stewardID, segment, FolderName);
        StewardAgentRuntime.EnsureNoLinks(stewardID, folder);
        Directory.CreateDirectory(folder);
        if (new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace < DiskReserveBytes)
            throw new IOException("the server's disk is nearly full.");
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxFileBytes)
            bytes = Encoding.UTF8.GetBytes(StartAndEnd(text, (int)((long)text.Length * (MaxFileBytes - 1024) / bytes.Length)));
        // Named after what it holds: the same output again is the same file and the same result text, which the
        // checks for repeated calls compare.
        string name = $"{tool}-{Convert.ToHexString(SHA256.HashData(bytes))[..10].ToLowerInvariant()}.txt";
        string path = Path.Combine(folder, name);
        string temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, ct);
            File.Move(temp, path, overwrite: true);
        }
        catch { try { File.Delete(temp); } catch { } throw; }
        Trim(folder, path, DateTime.UtcNow);
        return name;
    }

    /// <summary>Deletes what is too old, and the oldest beyond the folder's size and number of files.</summary>
    internal static void Trim(string folder, string? keep, DateTime now)
    {
        long bytes = 0;
        int files = 0;
        foreach (var file in new DirectoryInfo(folder).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc))
        {
            bytes += file.Length;
            files++;
            if (string.Equals(file.FullName, keep, StringComparison.OrdinalIgnoreCase)) continue;
            if (files <= MaxFiles && bytes <= MaxFolderBytes && now - file.LastWriteTimeUtc <= Kept) continue;
            try { file.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use: the next sweep takes it */ }
        }
    }

    /// <summary>Hourly: an agent that writes nothing more would otherwise keep its last outputs for good.</summary>
    public static void Sweep(string stewardID, DateTime now)
    {
        string runtimes = StewardAgentRuntime.HostPath(stewardID, "");
        if (!Directory.Exists(runtimes)) return;
        foreach (string runtime in Directory.EnumerateDirectories(runtimes))
        {
            string folder = Path.Combine(runtime, FolderName);
            if (new DirectoryInfo(folder) is { Exists: true, LinkTarget: null }) Trim(folder, null, now);
        }
    }

    private static int CountLines(string text) => text.AsSpan().Count('\n') + (text.EndsWith('\n') ? 0 : 1);

    internal static string Size(long bytes) => bytes < 1024 ? $"{bytes} bytes"
        : bytes < 1024 * 1024 ? $"{bytes / 1024.0:0} KB" : $"{bytes / (1024.0 * 1024):0.0} MB";
}
