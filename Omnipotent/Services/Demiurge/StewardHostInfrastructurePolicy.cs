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
        if (forms.Select(CS2ArbitrageBot.Steam.SteamIdentityVault.RefusalFor).FirstOrDefault(r => r != null) is { } refusal) return $"Not run: {refusal}.";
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
               "Get-Process) remain allowed in run_powershell/run_bash. Your own computer you restart with desktop op=restart " +
               "(what=browser or what=computer), without asking anyone. Use ensure_desktop_ready to run the supervised " +
               "recovery, and report anything neither can fix to Klives. If this was meant for another machine, such as a server " +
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
            ShellReading[]? readings = null;
            for (var token = ScriptFileToken.Match(source.Text);
                 token.Success && filesRead < MaxScriptFiles && tokensTried < MaxScriptTokens; token = token.NextMatch())
            {
                tokensTried++;
                if (source.Shell && Array.TrueForAll(readings ??= ShellReading.Of(source.Text, source.Language), r => r.OnlyNamesFile(token))) continue;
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

    // Words that may stand in front of a command in a bash conditional or loop.
    private const string Leading = @"^\s*(?:(?:if|then|elif|else|do|while|until|!)\s+)*";
    // Programs whose file arguments are committed, copied or run on another machine, not run here...
    private static readonly Regex RemoteProgram = Lookaround(Leading + @"(?<program>git|scp|sftp|rsync|ssh)(?:\.exe)?\s");
    // ...unless an option makes them start a local program, or the other machine is this one.
    private static readonly Regex RunsLocally = Lookaround(@"\w+command\b|--(?:upload|receive)-pack\b|\blocalhost\b|\b127\.|::1");
    private static readonly Regex GitRunsLocally = Lookaround(
        @"--exec\b|--extcmd\b|(?<!\S)-x\b|\b(?:bisect|hook)\s+run\b|\bforeach\b|\bfilter-branch\b|\bconfig\s|(?-i:(?<!\S)-c\s)");
    private static readonly Regex RsyncRunsLocally = Lookaround(@"(?:(?<!\S)-\w*e|--rsh)(?>[\s=]+)(?![""']?ssh\b)");
    // Asks whether the file is there; the answer is yes or no, never its content.
    private static readonly Regex ExistenceTest = Lookaround(Leading + @"(?:Test-Path|test\s+(?:!\s+)?-[a-z]|\[\[?\s+(?:!\s+)?-[a-z])\s");

    // A pipeline stage that only shows what it is given, or writes it to a file...
    private static readonly Regex OutputStage = Lookaround(
        @"^\s*(?:head|tail|grep|egrep|fgrep|wc|sort|uniq|cat|tee|Out-String|Out-Null|Out-Host|Write-Host|Select-Object|select|Select-String|sls|Sort-Object|Tee-Object|Measure-Object|measure|Format-\w+)(?:\.exe)?(?!\S)");
    // ...unless it names something that could run it, or keeps it in a variable.
    private static readonly Regex StageMayRun = Lookaround(
        @"(?<![\w.-])(?:(?:ba|z|da|k)?sh|pwsh|powershell|cmd|python[\d.]*|py|node|perl|ruby|php|iex|invoke-\w+|eval|exec|source|xargs)(?![\w-])" +
        @"|\s-(?:(?:out|pipeline)?variable|(?:out|pipeline)v\w*|ov|pv)\b|^\s*tee(?:-object)?\s(?:.*\s)?-v|^\s*(?:select|sort|measure|format-).*\$");

    // `if (...)`, `foreach (...)`: what stands in the brackets decides, and is not itself run as text.
    private static readonly Regex ConditionHeader = Lookaround(@"^(?:(?:else\s+)?if|elseif|foreach|for|while|until)$");
    // `try {`, `else {`: a body whose commands are the script's own.
    private static readonly Regex BodyHeader = Lookaround(@"^(?:try|finally|else|do|catch(?:\s*\[[^\]]*\](?:\s*,\s*\[[^\]]*\])*)?)$");
    private static readonly Regex SubshellHeader = Lookaround(@"^(?:then|else|do|!)$");
    private static readonly Regex CompoundOpen = Lookaround(@"^(?:(?:then|else|do|!)\s+)*(?:if|for|while|until|case|select)\b");
    private static readonly Regex CompoundClose = Lookaround(@"^(?:fi|done|esac)\b");
    private static readonly Regex OnlyRedirects = Lookaround(@"^(?:\d?>>?\s*(?:&\d|[^\s<>|&;()]+)\s*)+$");

    /// <summary>
    /// Splits a shell text once into its commands and knows, for each script file it names, which command
    /// that name belongs to. A name that is only an argument of git, scp, sftp, rsync or ssh is not followed,
    /// because the file does not run on this host: committing or uploading a server's own docker script is
    /// ordinary work. It is followed again when the command's output could be run here: piped into anything
    /// but a display command, substituted, or inside a block other than a plain subshell or the body of
    /// try, if or a loop.
    /// Bash and PowerShell quote differently, and a misread quote could hide a command, so the text is read
    /// in every way it may be meant and any reading in which the file could run here keeps it followed.
    /// </summary>
    private sealed class ShellReading
    {
        // How a command ends: the separator itself, or one of these.
        private const char TextEnd = '\0', And = 'A', Or = 'O';
        private const int MaxCommand = 8000;

        private sealed class Block
        {
            public Block? Parent;
            public bool Condition, Plain, Safe;
            /// <summary>The command right after the closing bracket; -1 while the block is open.</summary>
            public int After = -1;
            public readonly Stack<int> Compounds = new();
        }

        private sealed class Command
        {
            public int Start, Length;
            public char End;
            public Block Within = null!;
            public Block? Opens;
            public bool Blank, Substituted, Shown, Captured;
            public bool? OnlyNames;
        }

        private readonly string text;
        private readonly List<Command> commands = new();
        private readonly List<Block> blocks = new() { new Block { Plain = true } };
        private readonly List<(int Open, int Close)> compounds = new();
        private int cursor;

        private ShellReading(string text, char escape, bool quotesEndWithLine)
        {
            this.text = text;
            Split(escape, quotesEndWithLine);
            Judge();
        }

        public static ShellReading[] Of(string text, Language language) => language switch
        {
            Language.Bash => new ShellReading[] { new(text, '\\', false), new(text, '\\', true) },
            Language.PowerShell => new ShellReading[] { new(text, '`', false), new(text, '`', true) },
            _ => new ShellReading[] { new(text, '\\', false), new(text, '\\', true), new(text, '`', false), new(text, '`', true) },
        };

        /// <summary>True when the command that holds the token only names the file. Tokens are asked for in order.</summary>
        public bool OnlyNamesFile(Match token)
        {
            while (cursor < commands.Count - 1 && commands[cursor + 1].Start <= token.Index) cursor++;
            var command = commands[cursor];
            return command.OnlyNames ??= Judge(command);
        }

        private bool Judge(Command command)
        {
            if (command.Substituted || command.Length > MaxCommand) return false;
            string line = text.Substring(command.Start, command.Length);
            if (ExistenceTest.IsMatch(line)) return true;
            if (!command.Shown || command.Captured || !command.Within.Safe) return false;
            if (RemoteProgram.Match(line) is not { Success: true } remote || RunsLocally.IsMatch(line)) return false;
            return remote.Groups["program"].Value.ToLowerInvariant() switch
            {
                "git" => !GitRunsLocally.IsMatch(line),
                "rsync" => !RsyncRunsLocally.IsMatch(line),
                _ => true,
            };
        }

        private void Split(char escape, bool quotesEndWithLine)
        {
            Block block = blocks[0];
            int position = 0, start = 0;
            char quote = '\0', previous = TextEnd;
            bool substituted = false, expectBody = false;

            void End(int at, char end)
            {
                var span = text.AsSpan(start, at - start).Trim();
                var command = new Command
                {
                    Start = start, Length = at - start, End = end, Within = block, Substituted = substituted,
                    Blank = span.IsEmpty || span[0] == '#',
                };
                int index = commands.Count;
                commands.Add(command);
                // Headers are short; a long command is none.
                var header = span.Length <= 200 ? span : default;
                bool named = !command.Blank && header.Length > 0;
                bool bodyNext = false;

                if (named && CompoundOpen.IsMatch(header)) block.Compounds.Push(index);
                else if (named && CompoundClose.IsMatch(header) && block.Compounds.TryPop(out int open)) compounds.Add((open, index));

                if (end is '(' or '{')
                {
                    var opened = new Block { Parent = block };
                    if (end == '{') opened.Plain = command.Blank ? expectBody : named && BodyHeader.IsMatch(header);
                    else if (command.Blank) opened.Plain = previous is TextEnd or ';' or '\n' or And or Or or '(' or '{';
                    else if (named)
                    {
                        opened.Condition = previous != '|' && ConditionHeader.IsMatch(header);
                        opened.Plain = opened.Condition || SubshellHeader.IsMatch(header);
                    }
                    command.Opens = opened;
                    blocks.Add(opened);
                    block = opened;
                }
                else if (end is ')' or '}')
                {
                    if (block.Parent != null)
                    {
                        block.After = index + 1;
                        bodyNext = block.Condition;
                        block = block.Parent;
                    }
                }
                else if (end == '\n') bodyNext = command.Blank ? expectBody : named && BodyHeader.IsMatch(header);

                expectBody = bodyNext;
                previous = end;
                substituted = false;
            }

            while (position < text.Length)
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
                else if (c is ';' or '|' or '\n' or '(' or ')' or '{' or '}' or '&')
                {
                    char next = position < text.Length ? text[position] : '\0';
                    // 2>&1 and &> are redirections.
                    if (c == '&' && (next == '>' || (position > 1 && text[position - 2] == '>'))) continue;
                    int at = position - 1;
                    if (c is '&' or '|' && next == c) { position++; c = c == '&' ? And : Or; }
                    End(at, c);
                    start = position;
                }
            }
            start = Math.Min(start, text.Length);
            End(text.Length, TextEnd);
        }

        /// <summary>Works out, from the last command to the first, whose output is only shown.</summary>
        private void Judge()
        {
            int count = commands.Count;
            // For each position the first command from there on that is not an empty or comment line.
            var filled = new int[count + 1];
            filled[count] = count;
            for (int i = count - 1; i >= 0; i--)
            {
                var command = commands[i];
                filled[i] = command.Blank && command.End == '\n' ? filled[i + 1] : i;
                command.Shown = command.End switch
                {
                    '(' or '{' => false,
                    '|' => OnlyShows(i + 1),
                    // PowerShell lets the next line begin with the pipe.
                    '\n' when filled[i + 1] < count && commands[filled[i + 1]] is { Blank: true, End: '|' } => OnlyShows(filled[i + 1] + 1),
                    _ => true,
                };
            }

            bool OnlyShows(int from)
            {
                int stage = filled[from];
                // Bash writes |& to pipe the error output too.
                if (stage < count && commands[stage] is { Length: 0, End: '&' }) stage = filled[stage + 1];
                if (stage >= count) return false;
                var command = commands[stage];
                if (command.Blank || command.Substituted || !command.Shown || command.Length > MaxCommand) return false;
                var line = text.AsSpan(command.Start, command.Length);
                return OutputStage.IsMatch(line) && !StageMayRun.IsMatch(line);
            }

            // A block opened later is judged first: `try { }` depends on what follows the `catch { }`.
            for (int i = blocks.Count - 1; i > 0; i--)
            {
                var block = blocks[i];
                if (!block.Plain || block.After < 0) continue;
                var after = commands[block.After];
                block.Safe = after.Opens is { } following ? following.Safe
                    : after.Shown && !after.Substituted && after.Length <= MaxCommand
                        && (after.Blank || OnlyRedirects.IsMatch(text.AsSpan(after.Start, after.Length).Trim()));
            }
            blocks[0].Safe = true;
            for (int i = 1; i < blocks.Count; i++) blocks[i].Safe &= blocks[i].Parent!.Safe;

            // `for ...; do ...; done | bash` runs what every command of the loop prints.
            var captured = new int[count + 1];
            foreach (var (open, close) in compounds)
            {
                var closing = commands[close];
                bool runs = closing.End is '(' or '{'
                    ? text.AsSpan(closing.Start, closing.Length).TrimEnd().EndsWith(">")
                    : !closing.Shown;
                if (runs) { captured[open]++; captured[close]--; }
            }
            for (int i = 0, inside = 0; i < count; i++) commands[i].Captured = (inside += captured[i]) > 0;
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
