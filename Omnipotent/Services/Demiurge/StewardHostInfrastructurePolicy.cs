using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Steward agents may use the host shell for real work, but they must never "repair" the
/// infrastructure every Steward's computer runs on. On 2026-09-18 an agent's self-serve fix
/// (wsl --update, a standalone WSL MSI unsupported by the host's Windows build, and a Docker
/// Desktop reset) left Docker unable to start for every Steward for five days. Docker Desktop,
/// WSL, Hyper-V, Windows features and reboots belong to the supervised recovery in
/// <see cref="Containers.ContainerDependencyBootstrapper"/>; read-only diagnostics stay allowed.
/// </summary>
public static class StewardHostInfrastructurePolicy
{
    private static readonly HashSet<string> HostScriptTools = new(StringComparer.Ordinal)
    {
        "run_script", "execute_csharp", "run_bash", "run_powershell", "create_stimulus_hook",
    };

    // Declared before the patterns: static fields initialise in order.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(2);

    // Each pattern matches one mutating operation within a single command line. Reads such as
    // `docker ps`, `docker info`, `wsl --status` and `wsl -l -v` are deliberately not matched.
    private static readonly (Regex Pattern, string What)[] Rules =
    {
        (R(@"\bwsl(?:\.exe)?\b[^\r\n;|&]*?(?:--update|--shutdown|--unregister|--install|--uninstall|--import|--export|--set-version|--set-default-version|--terminate|--manage|--mount|--unmount|\s-t\s)"), "change WSL"),
        (R(@"\bmsiexec(?:\.exe)?\b"), "install or remove Windows packages"),
        (R(@"\bwinget(?:\.exe)?\b[^\r\n;|&]*\b(?:install|upgrade|uninstall|remove)\b[^\r\n;|&]*(?:docker|wsl|subsystem|hyper-?v)"), "install or remove Docker/WSL"),
        (R(@"(?:--reset|--factory-reset|--uninstall|\buninstall\b)[^\r\n]*docker|docker[^\r\n]*(?:--reset|--factory-reset|--uninstall)"), "reset or uninstall Docker Desktop"),
        // Not after a dot: proc.kill() in a script is a method on its own object.
        (R(@"(?:^|[^\w.])(?:Stop-Process|taskkill(?:\.exe)?|kill|pkill|Stop-Service|Restart-Service|Set-Service|Suspend-Service)\b[^\r\n;|&]*(?:docker|com\.docker|vmmem|vmcompute|LxssManager|WSLService|\bwsl\b|\bhns\b|vmms)"), "stop or restart Docker/WSL/Hyper-V processes or services"),
        (R(@"\bsc(?:\.exe)?[ \t]+(?:stop|config|delete|failure)\b[^\r\n;|&]*(?:docker|LxssManager|WSLService|vmcompute|hns|vmms)"), "reconfigure Docker/WSL/Hyper-V services"),
        (R(@"\b(?:Enable|Disable)-WindowsOptionalFeature\b|\b(?:Add|Remove)-WindowsCapability\b|\bdism(?:\.exe)?\b[^\r\n]*/(?:enable|disable)-feature"), "change Windows features"),
        (R(@"\b(?:Restart|Stop)-Computer\b|\bshutdown(?:\.exe)?\s+[/-][rsgpf]\b|\bbcdedit\b"), "restart or shut down the host"),
        (R(@"\b(?:New|Remove|Stop|Start|Restart|Set|Suspend|Checkpoint)-VM(?:Switch|Network\w*|Memory|Processor|HardDiskDrive)?\b|\b(?:New|Remove)-NetNat\b"), "change Hyper-V machines or networks"),
        (R(@"\bdocker(?:\.exe)?[ \t]+(?:system[ \t]+prune|volume[ \t]+(?:rm|prune)|image[ \t]+prune|container[ \t]+(?:rm|prune|kill|stop|restart|update)|network[ \t]+(?:rm|prune)|rm|rmi|kill|stop|restart|update|builder[ \t]+prune)\b"), "stop, remove or prune Docker objects shared by every Steward"),
        (R(@"(?:Set-Content|Add-Content|Out-File|Copy-Item|Move-Item|Remove-Item|>\s*)[^\r\n]*(?:\.wslconfig|Docker\\settings\.json|Docker/settings\.json)"), "edit WSL or Docker Desktop configuration"),
    };

    // In-process C# can name the program in a variable or build it from pieces, which a command-line
    // pattern cannot follow. Code that starts processes or drives services may therefore not hold the
    // shared infrastructure as a program or service name, that is as a whole string literal; an
    // identifier such as socket.Shutdown is ordinary code. Read-only diagnostics belong in run_powershell.
    private static readonly Regex InProcessLaunch = R(@"\bProcess\s*\.\s*Start\b|\bProcessStartInfo\b|\bnew\s+Process\s*\(|\bServiceController\b|\bManagementObject\b|\bWin32_Service\b|\bHostShell\b|\bRun(?:PowerShell|Bash|Shell)\w*\b");
    private static readonly Regex InfrastructureName = R(@"[""'](?:[^""'\r\n]*[\\/])?(?:(?:wsl|docker|dockerd|com\.docker\.\w+|Docker Desktop|dism|msiexec|winget|bcdedit|shutdown|vmcompute|vmms|vmmem|LxssManager|WSLService|hns|Hyper-?V)(?:\.exe)?|\.wslconfig)[""']");

    // A shell script that keeps the program name in a variable ($t = 'wsl'; & $t --update) hides it
    // from the command-line patterns: a quoted infrastructure name, a mutating flag and a call through
    // a variable together are treated as the same change.
    private static readonly Regex QuotedInfrastructureName = R(@"['""](?:wsl|docker|msiexec|dism|bcdedit|winget|sc)(?:\.exe)?['""]");
    private static readonly Regex MutatingArgument = R(@"--(?:update|shutdown|unregister|install|uninstall|import|set-version|set-default-version|terminate|reset|factory-reset)\b|\b(?:prune|rmi?|kill|stop|restart|uninstall)\b|/(?:enable|disable)-feature");
    private static readonly Regex VariableInvocation = R(@"(?:&|\bStart-Process\b|\bInvoke-Expression\b|\biex\b|\bInvoke-Command\b|\beval\b|\bexec\b)\s*[(""]?\s*\$|(?:^|[;|\n]|&&)\s*""?\$\{?\w+\}?""?\s+-");

    // Every rule above needs one of these on the line it matches. Text without them is not scanned further.
    private static readonly Regex InfrastructureKeyword = R(@"wsl|docker|msiexec|winget|dism|bcdedit|shutdown|vmmem|vmcompute|vmms|lxss|\bhns\b|(?:restart|stop)-computer|windowsoptionalfeature|windowscapability|-vm|netnat");
    // Lines up to this long are scanned whole; on longer ones (minified code) only this much around each keyword.
    private const int MaxLineSpan = 2000;

    // Any token naming a script file, e.g. `powershell -File repair.ps1`, `& .\fix.ps1`, `bash /project/x.sh`.
    // The leading lookbehind lets a match start only where a token starts, which keeps long unbroken text linear.
    private static readonly Regex ScriptFileToken = Lookaround(@"(?<![^\s'""`;|&<>(){}=,])(?<path>[^\s'""`;|&<>(){}=,]*\.(?:ps1|psm1|bat|cmd|sh|bash|py|js|mjs|cjs|csx|vbs))(?![\w.])");
    private static readonly Regex Base64Token = Lookaround(@"(?<![A-Za-z0-9+/])[A-Za-z0-9+/]{16,}={0,2}(?![A-Za-z0-9+/=])");
    private const int MaxScriptFiles = 16;
    private const int MaxScriptTokens = 512;
    private const long MaxScriptFileBytes = 1024 * 1024;

    // NonBacktracking: these run over whole script files, and the open-ended spans in the rules are
    // quadratic on long lines in the backtracking engine.
    private static Regex R(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, MatchTimeout);

    private static Regex Lookaround(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled, MatchTimeout);

    private static string Sub(string text, string pattern, string replacement) =>
        Regex.Replace(text, pattern, replacement, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout);

    /// <summary>
    /// Checks the inline script plus everything it hands to the shell indirectly: script files it
    /// names, base64 payloads such as -EncodedCommand, names split into concatenated or escaped
    /// pieces, and programs called with an argument list. /project and relative script paths resolve
    /// against <paramref name="stewardRoot"/>, the acting Steward's volume; without it only absolute
    /// host paths can be read, because another Steward's file of the same name says nothing about
    /// this command.
    /// </summary>
    public static string? FindViolation(string toolName, string? argumentsJson, string? stewardRoot = null)
    {
        if (!HostScriptTools.Contains(toolName)) return null;
        string script = ExtractScript(toolName, argumentsJson);
        if (string.IsNullOrWhiteSpace(script)) return null;
        bool inProcess = toolName is "execute_csharp" or "run_script";
        try
        {
            var language = toolName switch { "run_bash" => Language.Bash, "run_powershell" => Language.PowerShell, _ => Language.Unknown };
            foreach (var source in Sources(script, inProcess, language, ExtractWorkingDirectory(argumentsJson), stewardRoot))
                if (CheckSource(source) is { } violation) return violation;
            return null;
        }
        catch (RegexMatchTimeoutException)
        {
            return "HOST_INFRASTRUCTURE_CHECK_TIMEOUT: this command, or a script file it runs, could not be checked in time " +
                   "for changes to Docker, WSL or Windows features, so it was not run. Nothing is wrong with the command itself: " +
                   "call the tool again, or run fewer or smaller script files in one call.";
        }
    }

    /// <summary>One text to check: the inline script, a script file it runs, or a payload decoded from either.</summary>
    private readonly record struct Source(string Text, bool InProcess, bool Shell, int Depth, Language Language = Language.Unknown);

    private enum Language { Unknown, Bash, PowerShell }

    private static string? CheckSource(Source source)
    {
        var forms = Forms(source.Text);
        if (source.InProcess && forms.Any(f => InProcessLaunch.IsMatch(f)))
        {
            foreach (string form in forms)
                if (InfrastructureName.Match(form) is { Success: true } named)
                    return Violation("start Docker, WSL, Hyper-V or Windows-feature tools from in-process code", named.Value);
        }
        foreach (string form in forms)
        {
            string relevant = RelevantText(form);
            if (relevant.Length == 0) continue;
            foreach (var (pattern, what) in Rules)
            {
                var match = pattern.Match(relevant);
                if (match.Success) return Violation(what, match.Value);
            }
        }
        if (source.Shell)
        {
            string material = string.Join("\n", forms);
            if (QuotedInfrastructureName.Match(material) is { Success: true } quoted
                && MutatingArgument.IsMatch(material) && VariableInvocation.IsMatch(material))
                return Violation("run Docker, WSL or Windows-feature tools through a variable", quoted.Value);
        }
        return null;
    }

    /// <summary>The lines that name shared infrastructure; of a very long line, only the text around each name.</summary>
    private static string RelevantText(string text)
    {
        var kept = new StringBuilder();
        int position = 0;
        for (var hit = InfrastructureKeyword.Match(text); hit.Success; hit = InfrastructureKeyword.Match(text, position))
        {
            int start = Math.Max(position, hit.Index - MaxLineSpan);
            int lineBreak = hit.Index > start ? text.LastIndexOf('\n', hit.Index - 1, hit.Index - start) : -1;
            if (lineBreak >= 0) start = lineBreak + 1;
            int end = Math.Min(text.Length, hit.Index + hit.Length + MaxLineSpan);
            int next = text.IndexOf('\n', hit.Index, end - hit.Index);
            if (next >= 0) end = next + 1;
            // A span that continues the previous one is joined to it, so nothing is cut in half.
            if (start > position && kept.Length > 0) kept.Append('\n');
            kept.Append(text, start, end - start);
            position = end;
            if (position >= text.Length) break;
        }
        return kept.ToString();
    }

    private static string Violation(string what, string matched)
    {
        string snippet = matched.Length > 120 ? matched[..120] + "…" : matched;
        return "HOST_INFRASTRUCTURE_PROTECTED: Steward agents may not " + what + " on the Omnipotent host " +
               $"(matched \"{snippet.Trim()}\"). Docker, WSL, Hyper-V, Windows features and reboots are shared by every " +
               "Steward and are owned by Omnipotent's supervised desktop recovery. An agent-run repair on 2026-09-18 " +
               "(wsl --update, a WSL package the host could not run, and a Docker Desktop reset) took every Steward's " +
               "computer offline for five days. Read-only diagnostics (docker ps/info/logs, wsl --status, wsl -l -v, " +
               "Get-Process) remain allowed in run_powershell/run_bash. Use ensure_desktop_ready to run the supervised " +
               "recovery, and report anything it cannot fix to Klives. If this was meant for another machine, such as a server " +
               "you rent, nothing is wrong with it: run it from your own desktop with computer_terminal.";
    }

    private static IEnumerable<Source> Sources(string script, bool inProcess, Language language, string? workingDirectory, string? stewardRoot)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Source>();
        queue.Enqueue(new Source(script, inProcess, Shell: true, Depth: 0, language));
        int filesRead = 0, tokensTried = 0;
        while (queue.Count > 0)
        {
            var source = queue.Dequeue();
            yield return source;
            if (source.Depth > 2) continue;
            foreach (string decoded in DecodeBase64(source.Text))
                queue.Enqueue(source with { Text = decoded, Shell = true, Depth = source.Depth + 1, Language = Language.Unknown });
            if (source.Depth == 2) continue;
            var segments = SegmentScanner.Readings(source.Language);
            for (var token = ScriptFileToken.Match(source.Text);
                 token.Success && filesRead < MaxScriptFiles && tokensTried < MaxScriptTokens; token = token.NextMatch())
            {
                tokensTried++;
                if (source.Shell && Array.TrueForAll(segments, s => s.OnlyNamesFile(source.Text, token))) continue;
                foreach (string candidate in CandidatePaths(token.Groups["path"].Value, workingDirectory, stewardRoot))
                {
                    if (filesRead >= MaxScriptFiles) break;
                    string content;
                    string extension;
                    try
                    {
                        string full = Path.GetFullPath(candidate);
                        if (!seen.Add(full) || !File.Exists(full) || new FileInfo(full).Length > MaxScriptFileBytes) continue;
                        content = File.ReadAllText(full);
                        extension = Path.GetExtension(full).ToLowerInvariant();
                    }
                    catch { continue; /* unreadable or invalid path: the inline text is still checked */ }
                    filesRead++;
                    queue.Enqueue(new Source(content, InProcess: extension == ".csx",
                        Shell: extension is ".ps1" or ".psm1" or ".sh" or ".bash" or ".bat" or ".cmd", source.Depth + 1,
                        extension is ".sh" or ".bash" ? Language.Bash : extension is ".ps1" or ".psm1" ? Language.PowerShell : Language.Unknown));
                }
            }
        }
    }

    // Programs whose file arguments are committed, copied or run on another machine, not run here...
    private static readonly Regex RemoteProgram = Lookaround(@"^\s*(?:git|scp|sftp|rsync|ssh)(?:\.exe)?\s");
    // ...unless an option makes them start a local program, or the other machine is this one.
    private static readonly Regex RunsLocally = Lookaround(
        @"--exec\b|--extcmd\b|(?<!\S)-x\b|\b(?:bisect|hook)\s+run\b|\bforeach\b|\bfilter-branch\b|\bconfig\s|(?-i:(?<!\S)-c\s)|\w+command\b" +
        @"|--(?:upload|receive)-pack\b|(?:(?<!\S)-\w*e|--rsh)(?>[\s=]+)(?![""']?ssh\b)|\blocalhost\b|\b127\.|::1");

    /// <summary>
    /// Walks a shell text once and knows, at each script file it names, which command that name belongs
    /// to. A name that is only an argument of git, scp, sftp, rsync or ssh is not followed, because the file
    /// does not run on this host: committing or uploading a server's own docker script is ordinary work.
    /// Bash and PowerShell quote differently, and a misread quote could hide a command, so the text is read
    /// in every way it may be meant and any reading in which the file could run here keeps it followed.
    /// </summary>
    private sealed class SegmentScanner
    {
        private readonly char escape;
        private readonly bool quotesEndWithLine;
        private int position, segmentStart, depth;
        private char quote;
        private bool substituted;

        private SegmentScanner(char escape, bool quotesEndWithLine) { this.escape = escape; this.quotesEndWithLine = quotesEndWithLine; }

        public static SegmentScanner[] Readings(Language language) => language switch
        {
            Language.Bash => new SegmentScanner[] { new('\\', false), new('\\', true) },
            Language.PowerShell => new SegmentScanner[] { new('`', false), new('`', true) },
            _ => new SegmentScanner[] { new('\\', false), new('\\', true), new('`', false), new('`', true) },
        };

        public bool OnlyNamesFile(string text, Match token)
        {
            while (position < token.Index) Step(text);
            // Output of a substitution, a block or a pipe may be run by whatever receives it.
            if (depth > 0 || substituted) return false;
            int end = SegmentEnd(text, token.Index + token.Length);
            if (end < 0) return false;
            string segment = text[segmentStart..end];
            return RemoteProgram.IsMatch(segment) && !RunsLocally.IsMatch(segment);
        }

        /// <summary>Where the command ends, or -1 when it is piped onward, holds a substitution or is too long to tell.</summary>
        private int SegmentEnd(string text, int from)
        {
            var ahead = (SegmentScanner)MemberwiseClone();
            while (ahead.position < text.Length)
            {
                if (ahead.position - segmentStart > 8000) return -1;
                int at = ahead.position;
                ahead.Step(text);
                if (ahead.substituted || ahead.depth > depth) return -1;
                if (ahead.segmentStart == segmentStart || at < from) continue;
                bool pipe = text[at] == '|' && !(at + 1 < text.Length && text[at + 1] == '|');
                return pipe ? -1 : at;
            }
            return text.Length;
        }

        private void Step(string text)
        {
            char c = text[position++];
            if (quotesEndWithLine && c == '\n') quote = '\0';
            if (c == escape && quote != '\'')
            {
                if (position < text.Length && text[position] == '\r') position++;
                position++;
            }
            else if (quote == '\'') { if (c == '\'') quote = '\0'; }
            else if (c == '`' || (c == '$' && quote == '"' && position < text.Length && text[position] == '(')) substituted = true;
            else if (quote == '"') { if (c == '"') quote = '\0'; }
            else if (c is '"' or '\'') quote = c;
            else if (c == '#' && (position == 1 || char.IsWhiteSpace(text[position - 2])))
                while (position < text.Length && text[position] != '\n') position++;
            else if (c is ';' or '|' or '\n' or '(' or ')' or '{' or '}' || (c == '&' && !(position > 1 && text[position - 2] == '>')))
            {
                if (c is '(' or '{') depth++;
                else if (c is ')' or '}' && depth > 0) depth--;
                segmentStart = position;
                substituted = false;
            }
        }
    }

    /// <summary>
    /// The text as written plus the readings that undo simple disguises, each checked alongside the
    /// original and never instead of it: names joined from quoted pieces ('ws'+'l', "ws","l") without
    /// shell escapes (w`sl, w^sl, w''sl, w\sl), and a program called with an argument list
    /// (["docker","restart"], & 'docker' restart, Start-Process docker -ArgumentList 'restart') as the
    /// command line it runs.
    /// </summary>
    private static List<string> Forms(string text)
    {
        // Line continuations first, so a command split over lines reads as one.
        string plain = Sub(text, @"[ \t][`^\\]\r?\n", " ");

        string joined = Sub(plain, @"[""']\s*(?:\+|&|\.|,)\s*[""']", "").Replace("''", "").Replace("\"\"", "");
        joined = Sub(Sub(joined, "[`^]", ""), @"\\(?=[A-Za-z])", "");

        string command = Sub(Sub(plain, "[`^]", ""), @"[""']\s*(?:\+|&|\.)\s*[""']", "");
        command = Sub(command, @"[ \t]-(?:NoNewWindow|Wait|PassThru|FilePath|(?:Verb|WindowStyle)[ \t]+\w+)(?=\s)", "");
        command = Sub(command, @"[ \t]-Arg\w*(?:[ \t]+|:)(?:@?\([ \t]*)?", " ");
        command = Sub(command, @"[""'][\s\[\]()@]*,[\s\[\]()@]*[a-z$]{0,2}[""']", " ");
        command = Sub(command, @"[""']", "");

        return new[] { text, joined, command }.Distinct(StringComparer.Ordinal).ToList();
    }

    private static IEnumerable<string> DecodeBase64(string text)
    {
        int decoded = 0;
        foreach (Match token in Base64Token.Matches(text))
        {
            if (decoded >= 32) yield break;
            string value = token.Value;
            if (value.Length % 4 != 0) continue;
            byte[] bytes;
            try { bytes = Convert.FromBase64String(value); }
            catch { continue; }
            decoded++;
            // -EncodedCommand is UTF-16LE; other payloads are usually UTF-8.
            foreach (string candidate in new[] { Encoding.Unicode.GetString(bytes), Encoding.UTF8.GetString(bytes) })
            {
                int printable = candidate.Count(c => c is >= ' ' and <= '~' or '\r' or '\n' or '\t');
                if (candidate.Length > 0 && printable >= candidate.Length * 0.9) yield return candidate;
            }
        }
    }

    private static IEnumerable<string> CandidatePaths(string token, string? workingDirectory, string? stewardRoot)
    {
        string path = token.Trim().Replace('\\', '/');
        if (path.Length == 0 || path[0] is '$' or '%' or '~') yield break;
        var drive = Regex.Match(path, "^[A-Za-z]:/project(?:/(.*))?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (drive.Success) path = "/project/" + drive.Groups[1].Value;
        if (Regex.IsMatch(path, "^[A-Za-z]:/")) { yield return path; yield break; }
        var mounted = Regex.Match(path, "^/mnt/(?<drive>[A-Za-z])/(?<rest>.*)$");
        if (mounted.Success) { yield return mounted.Groups["drive"].Value + ":/" + mounted.Groups["rest"].Value; yield break; }
        if (path.StartsWith("/project/", StringComparison.Ordinal))
        {
            if (stewardRoot != null) yield return Path.Combine(stewardRoot, path[9..]);
            yield break;
        }
        if (path.StartsWith('/') || stewardRoot == null) yield break;
        if (!string.IsNullOrWhiteSpace(workingDirectory)) yield return Path.Combine(stewardRoot, workingDirectory, path);
        yield return Path.Combine(stewardRoot, path);
    }

    private static string? ExtractWorkingDirectory(string? argumentsJson)
    {
        try
        {
            var args = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            string value = ((string?)args["workingDirectory"] ?? "").Trim().Replace('\\', '/');
            if (value is "" or "/project") return null;
            if (value.StartsWith("/project/", StringComparison.Ordinal)) value = value[9..];
            return value.StartsWith('/') || value.Contains("..", StringComparison.Ordinal) ? null : value;
        }
        catch { return null; }
    }

    private static string ExtractScript(string toolName, string? argumentsJson)
    {
        try
        {
            var args = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (toolName == "create_stimulus_hook")
                return string.Equals((string?)args["sourceKind"], "script", StringComparison.OrdinalIgnoreCase)
                    ? (string?)args["sourceSpec"]?["script"] ?? ""
                    : "";
            string canonical = toolName is "run_script" or "execute_csharp" ? "code" : "script";
            return (string?)args[canonical] ?? (string?)args["command"] ?? (string?)args["code"] ?? "";
        }
        catch { return argumentsJson ?? ""; }
    }
}
