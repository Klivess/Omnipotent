using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Enforces the Demiurge product contract: an agent operates an external website through its
/// visible, persistent desktop. Shells remain first-class for installs, diagnostics, files and
/// software work, but cannot quietly replace the browser with Playwright/Selenium/headless/CDP
/// automation. The policy is intentionally semantic and narrow rather than banning scripts.
/// </summary>
public static class StewardDesktopInteractionPolicy
{
    private static readonly HashSet<string> ScriptTools = new(StringComparer.Ordinal)
    {
        "run_script", "execute_csharp", "run_bash", "run_powershell", "computer_terminal",
        "create_stimulus_hook",
    };

    private static readonly string[] BrowserAutomationMarkers =
    {
        "from playwright", "import playwright", "require(\"playwright", "require('playwright",
        "@playwright/test", "from selenium", "import selenium", "org.openqa.selenium",
        "selenium.webdriver", "require(\"puppeteer", "require('puppeteer", "from puppeteer",
        "sync_playwright().start", "async with async_playwright", "await async_playwright().start",
        "playwright.chromium.launch", "playwright.firefox.launch", "p.chromium.launch", "p.firefox.launch",
        "puppeteer.launch", "webdriver.chrome", "webdriver.firefox", "new chromedriver", "new firefoxdriver",
        "input.dispatchmouseevent", "input.dispatchkeyevent", "--remote-debugging-port",
        "chrome-remote-interface", "chromeremoteinterface",
    };

    private static readonly string[] BrowserActionMarkers =
    {
        "page.goto(", "page.click(", "page.fill(", "page.type(", "locator(", "find_element(",
        "--headless",
    };

    private static readonly string[] HiddenNetworkMutationMarkers =
    {
        "requests.post(", "requests.put(", "requests.patch(", "requests.delete(",
        "httpx.post(", "httpx.put(", "httpx.patch(", "httpx.delete(",
        ".postasync(", ".putasync(", ".patchasync(", ".deleteasync(",
        "axios.post(", "axios.put(", "axios.patch(", "axios.delete(",
        "httpmethod.post", "httpmethod.put", "httpmethod.patch", "httpmethod.delete",
        "method: 'post'", "method: \"post\"",
        "method:'post'", "method:\"post\"", "method = 'post'", "method = \"post\"",
    };

    /// <summary>
    /// Command-line flags that make an HTTP client send a body or a mutating verb. They only count
    /// inside a command that runs an HTTP client: on their own, `[ -d dir ]`, `docker run -d` and
    /// `git branch -d` are ordinary shell.
    /// </summary>
    private static readonly string[] HttpClientMutationFlags =
    {
        "-method post", "-method put", "-method patch", "-method delete",
        "--request post", "--request put", "--request patch", "--request delete",
        "-x post", "-x put", "-x patch", "-x delete", "--data ", "--data=", " -d ",
        "--form ", "--post-data",
    };

    private static readonly Regex HttpClientCommand = new(
        @"(?<![\w.$-])(?:curl|wget|http|https|xh|invoke-webrequest|invoke-restmethod|iwr|irm)(?:\.exe)?(?![\w:-])",
        RegexOptions.Compiled);

    private static readonly HashSet<string> HttpClients = new(StringComparer.Ordinal)
    {
        "curl", "wget", "http", "https", "xh", "invoke-webrequest", "invoke-restmethod", "iwr", "irm",
    };

    private static readonly HashSet<string> ShellKeywords = new(StringComparer.Ordinal)
    {
        "if", "then", "else", "elif", "do", "while", "until", "!", "return",
    };

    /// <summary>Commands that run the command given after their own options.</summary>
    private static readonly HashSet<string> CommandWrappers = new(StringComparer.Ordinal)
    {
        "sudo", "doas", "env", "xargs", "time", "timeout", "nohup", "nice", "ionice", "stdbuf", "setsid",
        "exec", "-exec", "-execdir", "command", "builtin", "eval", "watch", "parallel", "flock", "ssh",
        "cmd", "/c", "/k", "powershell", "pwsh", "-command", "wsl", "busybox", "proxychains", "proxychains4", "torsocks",
        "start", "start-process", "saps", "-filepath",
    };

    /// <summary>Wrappers that also start a new command when they follow some other command's words.</summary>
    private static readonly HashSet<string> CommandRestarts = new(StringComparer.Ordinal)
    {
        "exec", "-exec", "-execdir", "-command", "/c", "/k", "-filepath",
    };

    /// <summary>PowerShell's Start-Process: its -ArgumentList may come before the program.</summary>
    private static readonly HashSet<string> ProcessStarters = new(StringComparer.Ordinal)
    {
        "start", "start-process", "saps",
    };

    /// <summary>Wrappers that take an operand (a lock file, host or container) before the command.</summary>
    private static readonly HashSet<string> WrappersWithOperand = new(StringComparer.Ordinal)
    {
        "timeout", "flock", "ssh", "exec",
    };

    private static readonly Regex AssignmentPrefix = new(@"^\$?[\w:]+\+?=", RegexOptions.Compiled);

    public static string? FindViolation(StewardSettings settings, string toolName, string? argumentsJson,
        string? stewardRoot = null)
    {
        string extracted = ExtractScript(toolName, argumentsJson);
        string raw = (argumentsJson ?? "") + "\n" + extracted;
        if (Regex.IsMatch(raw, @"(?i)(?:https?://)?(?:api\.)?mail\.tm(?:[/\s'""}]|$)"))
            return "DISPOSABLE_MAIL_PROHIBITED: mail.tm is not an account dependency for Demiurge. " +
                   "Create or reuse an @klive.dev mailbox with klivemail op:create_mailbox, wait through the native klivemail tool, and enter the code in the visible browser.";
        if (!settings.DesktopFirstWebsiteInteraction) return null;

        if (toolName == "http_request")
        {
            try
            {
                var request = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
                string method = ((string?)request["method"] ?? "GET").Trim().ToUpperInvariant();
                string url = (string?)request["url"] ?? "";
                if (StewardApiRequest.IsWrite(method) && IsPublicUrl(url) && Uri.TryCreate(url, UriKind.Absolute, out var target)
                    && StewardApiRequest.WhyInBrowser(request, target) is { } why)
                    return $"DESKTOP_INTERACTION_REQUIRED: nothing was sent, because {why}. Websites are used in the browser on your computer. "
                        + "A service's official API may be written to with http_request when the call carries your own API key: "
                        + ApiHowTo;
            }
            catch { }
            return null;
        }

        if (toolName == "computer_cdp")
            return FindCdpViolation(argumentsJson);

        if (!ScriptTools.Contains(toolName)) return null;

        string script = extracted;
        if (string.IsNullOrWhiteSpace(script)) return null;
        string material = script;
        if (!string.IsNullOrWhiteSpace(stewardRoot))
            material += "\n" + ReadInvokedStewardScripts(script, stewardRoot!);

        string lower = material.ToLowerInvariant();
        bool direct = BrowserAutomationMarkers.Any(lower.Contains)
            || BrowserActionMarkers.Any(lower.Contains)
               && (lower.Contains("browser", StringComparison.Ordinal)
                   || lower.Contains("chromium", StringComparison.Ordinal)
                   || lower.Contains("firefox", StringComparison.Ordinal)
                   || lower.Contains("webdriver", StringComparison.Ordinal)
                   || lower.Contains("playwright", StringComparison.Ordinal)
                   || lower.Contains("puppeteer", StringComparison.Ordinal)
                   || lower.Contains("page.", StringComparison.Ordinal));
        bool rawCdp = lower.Contains("9222", StringComparison.Ordinal) &&
            (lower.Contains("devtools", StringComparison.Ordinal) || lower.Contains("websocket", StringComparison.Ordinal)
             || lower.Contains("runtime.evaluate", StringComparison.Ordinal) || lower.Contains("page.navigate", StringComparison.Ordinal));
        bool syntheticDesktopInput = lower.Contains("xdotool", StringComparison.Ordinal) &&
            (lower.Contains(" click", StringComparison.Ordinal) || lower.Contains(" type", StringComparison.Ordinal)
             || lower.Contains(" key", StringComparison.Ordinal));
        bool scriptedBrowserLaunch = Regex.IsMatch(lower,
            @"(?im)(?:^|[\s;&|])(?:chromium(?:-browser)?|google-chrome|firefox(?:-esr)?)\s+[^\r\n]*(?:https?://|--remote-debugging)");
        bool hiddenNetworkMutation = (HiddenNetworkMutationMarkers.Any(lower.Contains) || HttpClientMutates(lower))
            && Regex.Matches(material, @"https?://[^\s'""<>]+", RegexOptions.IgnoreCase)
                .Cast<Match>().Any(m => IsPublicUrl(m.Value));
        if (!direct && !rawCdp && !syntheticDesktopInput && !scriptedBrowserLaunch && !hiddenNetworkMutation) return null;

        return ViolationText(hiddenNetworkMutation
            ? "hidden mutation of a public website over HTTP"
            : "hidden browser automation");
    }

    /// <summary>True when a shell command runs an HTTP client with a body or mutating-verb flag after
    /// it. Line continuations are joined first. Each line is also read on its own, so an apostrophe
    /// in earlier text (a comment, a heredoc) cannot hide a later command inside a quote.</summary>
    private static bool HttpClientMutates(string lower)
    {
        if (!HttpClientCommand.IsMatch(lower)) return false;
        string joined = Regex.Replace(lower, @"[\\`]\r?\n", " ");
        return Mutates(joined) || joined.Split('\n').Any(Mutates);

        static bool Mutates(string text) => RunsMutatingHttpClient(text, 0) || LaunchesMutatingHttpClient(text);
    }

    /// <summary>Quotes, commas and runs of whitespace read as one space, so a flag counts at the start
    /// of a quoted argument and when it is its own list element.</summary>
    private static bool HasMutationFlag(string arguments)
    {
        string flat = " " + Regex.Replace(arguments, @"[\s""',]+", " ") + " ";
        return HttpClientMutationFlags.Any(flat.Contains);
    }

    private static string ProgramName(string word)
    {
        string name = word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
    }

    private sealed class Literal { public string Text = ""; public LiteralGroup? Group; }

    /// <summary>The string literals of one call, list or object initializer.</summary>
    private sealed class LiteralGroup
    {
        public char Open;
        public bool Collects, Constructs;
        public readonly List<Literal> Literals = new();
    }

    private static readonly Regex AfterNew = new(@"\bnew\b\s*[\w.<>]*\s*(?:\[[^\[\]]*\]\s*)?$", RegexOptions.Compiled);
    private static readonly Regex ArgumentString = new(@"^\s*(?:-|[{$""']|https?://).*\S\s+\S", RegexOptions.Compiled | RegexOptions.Singleline);

    /// <summary>
    /// Finds a client that program code starts by name: Process.Start("curl", "-X POST ..."),
    /// new ProcessStartInfo("curl") { Arguments = ... }, subprocess.run(["curl", ...]). There the
    /// program and its arguments are separate string literals, which the shell reading sees apart.
    /// </summary>
    private static bool LaunchesMutatingHttpClient(string script)
    {
        var groups = new Stack<LiteralGroup>();
        var literals = new List<Literal>();
        LiteralGroup? constructed = null; // the last closed "new X(...)", whose initializer may follow
        int constructedEnd = -1, literalEnd = -1;
        for (int i = 0; i < script.Length; i++)
        {
            char c = script[i];
            if (c is '"' or '\'')
            {
                int end = ReadLiteral(script, i, out string text);
                if (end < 0) continue;
                // The literal may itself be code: node -e '...', python -c "...".
                if (text.AsSpan().IndexOfAny('"', '\'') >= 0 && LaunchesMutatingHttpClient(text)) return true;
                string gap = literalEnd >= 0 ? script[(literalEnd + 1)..i] : "";
                if (gap.Contains('+') && gap.All(g => g is '+' or '$' or '@' || char.IsWhiteSpace(g)))
                    literals[^1].Text += text;
                else if (text.Length > 0)
                {
                    var literal = new Literal { Text = text, Group = groups.Count > 0 && groups.Peek().Collects ? groups.Peek() : null };
                    literal.Group?.Literals.Add(literal);
                    literals.Add(literal);
                }
                if (literals.Count > 0) literalEnd = end;
                i = end;
            }
            else if (c is '(' or '[' or '{')
            {
                string before = script[Math.Max(0, i - 120)..i];
                bool constructs = AfterNew.IsMatch(before);
                if (c == '{' && constructed != null && string.IsNullOrWhiteSpace(script[(constructedEnd + 1)..i]))
                {
                    constructed.Open = c;
                    groups.Push(constructed);
                }
                else groups.Push(new LiteralGroup
                {
                    Open = c,
                    Constructs = constructs && c == '(',
                    // A block of code is not a call: only an initializer's braces hold arguments.
                    Collects = c != '{' || constructs || groups.Count > 0 && groups.Peek() is { Open: '{', Collects: true },
                });
                constructed = null;
            }
            else if (c is ')' or ']' or '}')
            {
                char open = c == ')' ? '(' : c == ']' ? '[' : '{';
                if (!groups.Any(g => g.Open == open)) continue;
                while (groups.Peek().Open != open) groups.Pop();
                var group = groups.Pop();
                if (StartsMutatingClient(group.Literals)) return true;
                // string.Format(...) or a list after the program name is part of its arguments.
                if (groups.Count > 0 && groups.Peek().Literals.Count > 0) groups.Peek().Literals.AddRange(group.Literals);
                (constructed, constructedEnd) = (group.Constructs && c == ')' ? group : null, i);
            }
            else if (c == ';' && groups.Count > 0)
            {
                if (StartsMutatingClient(groups.Peek().Literals)) return true;
                groups.Peek().Literals.Clear();
            }
        }

        // The arguments may also be set apart from the program: psi.Arguments = "...", var args = "...".
        // Only text shaped like an argument string counts, and not when it is given to another program.
        if (!literals.Any(l => ProgramName(l.Text.Trim()) is "curl" or "wget" or "xh")) return false;
        return literals.Any(l => ArgumentString.IsMatch(l.Text)
            && !(l.Group?.Literals.FirstOrDefault() is { } first && first != l
                && !first.Text.Any(char.IsWhiteSpace) && !HttpClients.Contains(ProgramName(first.Text)))
            && HasMutationFlag(Regex.Replace(OwnArguments(l.Text, 0, l.Text.Length, MatchPairs(l.Text)), @"""[^""]*""|'[^']*'", " ")));
    }

    private static bool StartsMutatingClient(List<Literal> literals)
    {
        if (literals.Count < 2) return false;
        string program = literals[0].Text.Trim();
        if (HttpClients.Contains(ProgramName(program)))
            return HasMutationFlag(string.Join(" ", literals.Skip(1).Select(l => l.Text)));
        // Another program may run the client: ("cmd", "/c curl ..."), ["docker", "exec", "web", "curl", ...].
        return !program.Any(char.IsWhiteSpace) && RunsMutatingHttpClient(string.Join(" ", literals.Select(l => l.Text)), 1);
    }

    /// <summary>Index of the closing quote of the literal at <paramref name="start"/>, or -1. A single
    /// quote has to close on its own line, or it is an apostrophe.</summary>
    private static int ReadLiteral(string script, int start, out string text)
    {
        char quote = script[start];
        bool verbatim = quote == '"' && start > 0
            && (script[start - 1] == '@' || script[start - 1] == '$' && start > 1 && script[start - 2] == '@');
        var value = new System.Text.StringBuilder();
        text = "";
        for (int i = start + 1; i < script.Length; i++)
        {
            char c = script[i], next = i + 1 < script.Length ? script[i + 1] : '\0';
            if (c == '\n' && quote == '\'') return -1;
            if (verbatim ? c == '"' && next == '"' : c == '\\' && (next == quote || next == '\\') || c == '`' && next == '"')
            {
                value.Append(next);
                i++;
                continue;
            }
            if (c == quote) { text = value.ToString(); return i; }
            value.Append(c);
        }
        return -1;
    }

    /// <summary>
    /// Splits a script into commands on separators outside quotes and brackets, so a client and all
    /// its arguments stay together, and checks each one. The text inside quotes and brackets is read
    /// as a script of its own: it may be a subshell, a block, or the argument of bash -c.
    /// </summary>
    private static bool RunsMutatingHttpClient(string script, int depth)
    {
        if (depth > 12 || !HttpClientCommand.IsMatch(script)) return false;
        var closes = MatchPairs(script);
        var words = new List<(int start, int end)>();
        int wordStart = -1;
        for (int i = 0; i <= script.Length; i++)
        {
            char c = i < script.Length ? script[i] : '\n';
            if (closes.TryGetValue(i, out int close))
            {
                if (wordStart < 0) wordStart = i;
                string inner = script[(i + 1)..close];
                if (c == '"') inner = Regex.Replace(inner, @"[\\`]([""\\])", "$1");
                else if (c == '\'') inner = inner.Replace(@"'\''", "'");
                if (RunsMutatingHttpClient(inner, depth + 1)) return true;
                i = close;
                continue;
            }
            if (IsEscapedPair(script, i)) { if (wordStart < 0) wordStart = i; i++; continue; }
            bool comment = StartsComment(script, i);
            bool separator = comment || c is '\n' or ';' or '|' or '(' or ')' or '{' or '}'
                || c == '&' && !(i > 0 && script[i - 1] == '>') && !(i + 1 < script.Length && script[i + 1] == '>');
            if (!separator && !char.IsWhiteSpace(c)) { if (wordStart < 0) wordStart = i; continue; }
            if (wordStart >= 0) { words.Add((wordStart, i)); wordStart = -1; }
            if (!separator) continue;
            int client = HttpClientArgumentsStart(script, words);
            if (client >= 0)
            {
                if (HasMutationFlag(OwnArguments(script, client, i, closes))) return true;
            }
            words.Clear();
            if (comment) i = LineEnd(script, i) - 1;
        }
        return false;
    }

    /// <summary>
    /// The arguments with the body of every command substitution left out: in
    /// curl "https://site/$(date -d yesterday)" the -d belongs to date. The bodies are checked as scripts
    /// of their own. Single-quoted text, plain brackets and PowerShell's @(...) stay as they are.
    /// </summary>
    private static string OwnArguments(string script, int from, int to, Dictionary<int, int> closes)
    {
        var own = new System.Text.StringBuilder();
        int quoteEnd = -1; // end of the double-quoted string being read
        for (int i = from; i < to; i++)
        {
            char c = script[i], next = i + 1 < to ? script[i + 1] : '\0';
            bool quoted = i < quoteEnd;
            int end = -1;
            if (IsEscapedPair(script, i)) { own.Append(c).Append(next); i++; continue; }
            if (!quoted && c == '\'' && closes.TryGetValue(i, out int literalEnd))
            {
                own.Append(script, i, literalEnd - i + 1);
                i = literalEnd;
                continue;
            }
            if (!quoted && c == '"' && closes.TryGetValue(i, out int close)) quoteEnd = close;
            else if (next == '(' && (c == '$' || !quoted && c is '<' or '>'))
            {
                end = quoted ? SubstitutionEnd(script, i + 1, quoteEnd, 0) : closes.GetValueOrDefault(i + 1, -1);
                // PowerShell's $("-X", "POST") is a value, not a command.
                if (end >= 0 && FlagValue.IsMatch(script[(i + 2)..end])) end = -1;
            }
            else if (c == '`' && (char.IsAsciiLetter(next) || next is '/' or '.' or '_')) // else PowerShell's escape
                end = quoted ? script.IndexOf('`', i + 1, quoteEnd - i - 1) : closes.GetValueOrDefault(i, -1);
            if (end >= 0 && end < to) { own.Append("$()"); i = end; }
            else own.Append(c);
        }
        return own.ToString();
    }

    private static readonly Regex FlagValue = new(@"^[\s""'@(]*-", RegexOptions.Compiled);

    /// <summary>Where the HTTP client's arguments start when the command runs one, else -1. The client has to
    /// be in command position: first, or after a keyword, a wrapper with its options, or an assignment.</summary>
    private static int HttpClientArgumentsStart(string script, List<(int start, int end)> words)
    {
        bool searching = false, wrapped = false, operand = false, afterOption = false;
        int starterEnd = -1;
        foreach (var (start, end) in words)
        {
            string word = script[start..end].Trim('"', '\'').TrimStart('@');
            if (word is "=" or "+=") { searching = wrapped = false; continue; }
            if (word.Length == 0) continue; // start "" program
            string name = word is "/c" or "/k" ? word : word.Contains("://", StringComparison.Ordinal) ? "" : ProgramName(word);
            if (searching && !CommandRestarts.Contains(name)) continue;
            if (HttpClients.Contains(name)) return starterEnd >= 0 ? starterEnd : end;
            if (ProcessStarters.Contains(name)) starterEnd = end;
            if (CommandWrappers.Contains(name))
            {
                (searching, wrapped, operand, afterOption) = (false, true, WrappersWithOperand.Contains(name), false);
                continue;
            }
            var assignment = AssignmentPrefix.Match(word);
            if (assignment.Success)
            {
                // PowerShell's $r=irm ... runs the client; a shell's TOOL=curl only names it.
                if (word[0] == '$' && HttpClients.Contains(word[assignment.Length..])) return end;
                continue;
            }
            if (ShellKeywords.Contains(name)) continue;
            if (wrapped)
            {
                if (word.Length > 0 && word[0] is '-' or '<' or '>' || Regex.IsMatch(word, @"^(?:/[a-z]|\d+(?:\.\d+)?[smhd]?)$"))
                {
                    afterOption = word[0] == '-';
                    continue;
                }
                if (afterOption) { afterOption = false; continue; } // the option's value
                if (operand) { operand = false; continue; }
            }
            searching = true; // some other command: only its -exec, or an assignment, starts a new one
        }
        return -1;
    }

    /// <summary>Opening index to closing index of every quoted string and bracket pair. An opener that
    /// is never closed is left out and reads as an ordinary character.</summary>
    private static Dictionary<int, int> MatchPairs(string script)
    {
        var closes = new Dictionary<int, int>();
        var open = new Stack<int>();
        for (int i = 0; i < script.Length; i++)
        {
            char c = script[i];
            if (IsEscapedPair(script, i)) { i++; continue; }
            if (StartsComment(script, i)) { i = LineEnd(script, i) - 1; continue; }
            if (c is '"' or '\'' or '`')
            {
                int close = c == '"' ? DoubleQuoteEnd(script, i) : script.IndexOf(c, i + 1);
                while (c == '\'' && close > 0 && string.CompareOrdinal(script, close, @"'\''", 0, 4) == 0)
                    close = script.IndexOf(c, close + 4);
                if (close > 0) { closes[i] = close; i = close; }
            }
            else if (c is '(' or '{') open.Push(i);
            else if (c == ')' && open.Count > 0 && script[open.Peek()] == '(') closes[open.Pop()] = i;
            else if (c == '}' && open.Any(o => script[o] == '{'))
            {
                while (script[open.Peek()] != '{') open.Pop();
                closes[open.Pop()] = i;
            }
        }
        return closes;
    }

    /// <summary>A quote inside $( ... ) belongs to the substitution and does not end the string around it.
    /// When a substitution is not closed, the next quote ends the string.</summary>
    private static int DoubleQuoteEnd(string script, int start)
    {
        int end = DoubleQuoteEnd(script, start, Math.Min(script.Length, start + MaxNestedQuote), 0, nested: true);
        return end >= 0 ? end : DoubleQuoteEnd(script, start, script.Length, 0, nested: false);
    }

    /// <summary>Bounds the search for a substitution's end, so unclosed ones in a large file stay cheap.</summary>
    private const int MaxNestedQuote = 16 * 1024;

    private static int DoubleQuoteEnd(string script, int start, int limit, int depth, bool nested)
    {
        bool substitution = false; // inside a shell `command`, where a backtick is not PowerShell's escape
        for (int i = start + 1; i < limit; i++)
        {
            if (script[i] == '"') return i;
            if (script[i] == '\\') i++;
            else if (script[i] == '`')
            {
                if (!substitution && i + 1 < limit && script[i + 1] == '"') i++;
                else substitution = !substitution;
            }
            else if (nested && script[i] == '$' && i + 1 < limit && script[i + 1] == '(')
            {
                i = SubstitutionEnd(script, i + 1, limit, depth + 1);
                if (i < 0) return -1;
            }
        }
        return -1;
    }

    /// <summary>Index of the bracket that closes the $( whose bracket is at <paramref name="open"/>, or -1.</summary>
    private static int SubstitutionEnd(string script, int open, int limit, int depth)
    {
        if (depth > 12) return -1;
        int brackets = 0;
        for (int i = open; i < limit; i++)
        {
            char c = script[i];
            if (c == '\\' || c == '`' && i + 1 < limit && script[i + 1] == '"') i++;
            else if (StartsComment(script, i)) i = LineEnd(script, i);
            else if (c == '(') brackets++;
            else if (c == ')' && --brackets == 0) return i;
            else if (c is '"' or '\'')
            {
                i = c == '"' ? DoubleQuoteEnd(script, i, limit, depth, nested: true) : script.IndexOf(c, i + 1, limit - i - 1);
                if (i < 0) return -1;
            }
        }
        return -1;
    }

    private static bool IsEscapedPair(string script, int i) =>
        i + 1 < script.Length && script[i] == '\\' && script[i + 1] is '"' or '\'' or '\\' or '`';

    private static bool StartsComment(string script, int i) =>
        i < script.Length && script[i] == '#'
        && (i == 0 || char.IsWhiteSpace(script[i - 1]) || script[i - 1] is ';' or '|' or '&');

    private static int LineEnd(string script, int i)
    {
        int end = script.IndexOf('\n', i);
        return end < 0 ? script.Length : end;
    }

    /// <summary>
    /// computer_cdp drives the same visible, persistent browser through the audited tool path, so
    /// its input, dialog, file, target and screenshot actions are first-party browser operations like
    /// any other. Only its two raw escape hatches can hide work, and under the browser-first contract
    /// they are held to what op=script already allows: no page-script network calls, and raw
    /// commands limited to reading state and driving the visible page.
    /// </summary>
    private static readonly string[] HiddenPageScriptMarkers =
    {
        "fetch(", "xmlhttprequest", "sendbeacon", "new websocket", "websocket(", "eventsource",
        "importscripts", "serviceworker.register", ".requestsubmit(",
    };

    private static readonly Regex VisibleCdpMethod = new(
        @"^(?:(?:DOM|CSS|Accessibility|DOMSnapshot|Overlay|Log|Performance|Memory|Animation|LayerTree|Input)\.\w+" +
        @"|Page\.(?:get\w+|navigate|reload|bringToFront|captureScreenshot|handleJavaScriptDialog|stopLoading|navigateToHistoryEntry|setInterceptFileChooserDialog|enable|disable)" +
        @"|Runtime\.(?:getProperties|releaseObject|releaseObjectGroup|enable|disable|getHeapUsage)" +
        @"|(?:Network|Storage|Target|Browser|SystemInfo|Emulation)\.get\w+" +
        @"|Target\.activateTarget|Browser\.getVersion|Browser\.getWindowForTarget)$",
        RegexOptions.Compiled);

    private static string? FindCdpViolation(string? argumentsJson)
    {
        JObject args;
        try { args = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson); }
        catch { return null; }
        string action = ((string?)args["action"] ?? "").Trim().ToLowerInvariant();
        if (action == "evaluate")
        {
            string expression = ((string?)args["expression"] ?? "").ToLowerInvariant();
            return HiddenPageScriptMarkers.Any(expression.Contains)
                ? ViolationText("a page script that makes its own network requests (computer_cdp evaluate)")
                : null;
        }
        if (action == "send")
        {
            string method = ((string?)args["method"] ?? "").Trim();
            return VisibleCdpMethod.IsMatch(method)
                ? null
                : ViolationText($"the raw DevTools command {method} (computer_cdp send; only reads and visible-page driving are allowed here)");
        }
        return null;
    }

    /// <summary>How an agent writes to an official API, for a refusal that has to say it.</summary>
    internal const string ApiHowTo = "create the key in the service's own developer settings, store it with account_update (or vault_save), and put its token in 'headers', "
        + "for example {\"Authorization\": \"Bearer {account:service/api_key}\"}.";

    private static string ViolationText(string reason) =>
        $"DESKTOP_INTERACTION_REQUIRED: the browser-first policy blocked {reason}. " +
               "Operate the live account through the first-party browser tool (open/navigate/inspect/click/fill/" +
               "type/select/check/scroll/wait/history/tabs; script is the bounded last resort on that same visible tab) " +
               "and the desktop OCR/input tool. These structured operations work without model vision. Shells are for " +
               "installs, files, diagnostics and ordinary CLI work, not a second Playwright/Selenium/headless/raw-CDP " +
               "browser. To write to a service's official API with your own key, use http_request (headers, body, form). Retrieve email codes with klivemail op=wait_for_code, then enter them through the audited browser/desktop input path.";

    private static string ExtractScript(string toolName, string? argumentsJson)
    {
        try
        {
            var args = JObject.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
            if (toolName == "create_stimulus_hook")
                return string.Equals((string?)args["sourceKind"], "script", StringComparison.OrdinalIgnoreCase)
                    ? (string?)args["sourceSpec"]?["script"] ?? ""
                    : "";
            string canonical = toolName == "computer_terminal" ? "command" : toolName is "run_script" or "execute_csharp" ? "code" : "script";
            return (string?)args[canonical] ?? (string?)args["command"] ?? (string?)args["code"] ?? "";
        }
        catch { return ""; }
    }

    private static string ReadInvokedStewardScripts(string command, string stewardRoot)
    {
        var result = new List<string>();
        // Covers python file.py, python3 /project/file.py and a quoted equivalent. It intentionally
        // does not try to implement a shell parser; ambiguous paths simply receive normal policy.
        foreach (Match match in Regex.Matches(command,
                     @"(?ix)\b(?:python(?:3(?:\.\d+)?)?|/\S*/python(?:3(?:\.\d+)?)?|node|bash|sh|pwsh|powershell)\s+(?:-[A-Za-z]+\s+)*(?:['""])?(?<path>[^'""\s;|&]+\.(?:py|js|mjs|cjs|ps1|sh))"))
        {
            string relative = match.Groups["path"].Value.Replace('\\', '/');
            if (relative.StartsWith("/project/", StringComparison.Ordinal)) relative = relative[9..];
            else if (relative.StartsWith("/", StringComparison.Ordinal)) continue;
            try
            {
                string root = Path.GetFullPath(stewardRoot);
                string full = Path.GetFullPath(Path.Combine(root, relative));
                string rel = Path.GetRelativePath(root, full);
                if (Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    continue;
                if (File.Exists(full) && new FileInfo(full).Length <= 2 * 1024 * 1024)
                    result.Add(File.ReadAllText(full));
            }
            catch { }
        }
        return string.Join("\n", result);
    }

    private static bool IsPublicUrl(string value)
    {
        string candidate = value.TrimEnd('.', ',', ')', ']', '}');
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")) return false;
        if (uri.IsLoopback) return false;
        string host = uri.Host.TrimEnd('.');
        if (host.Equals("host.docker.internal", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) return false;
        if (!System.Net.IPAddress.TryParse(host, out var ip)) return true;
        byte[] bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
            return !(bytes[0] == 10 || bytes[0] == 127 || bytes[0] == 169 && bytes[1] == 254
                || bytes[0] == 172 && bytes[1] is >= 16 and <= 31
                || bytes[0] == 192 && bytes[1] == 168);
        return !(ip.Equals(System.Net.IPAddress.IPv6Loopback) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal);
    }
}
