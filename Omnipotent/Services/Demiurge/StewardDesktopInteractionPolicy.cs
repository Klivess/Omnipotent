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
        @"(?<![\w.$-])(?:curl|wget|http|https|xh|invoke-webrequest|invoke-restmethod|iwr|irm)(?:\.exe)?(?=[\s""'])",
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
        "cmd", "wsl", "busybox", "start", "proxychains", "proxychains4", "torsocks",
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
                if (method is not ("GET" or "HEAD" or "OPTIONS") && IsPublicUrl(url))
                    return ViolationText("a direct mutating HTTP request to a public website");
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
        return RunsMutatingHttpClient(joined, 0) || joined.Split('\n').Any(line => RunsMutatingHttpClient(line, 0));
    }

    /// <summary>
    /// Splits a script into commands on separators outside quotes and brackets, so a client and all
    /// its arguments stay together, and checks each one. The text inside quotes and brackets is read
    /// as a script of its own: it may be a subshell, a block, or the argument of bash -c.
    /// </summary>
    private static bool RunsMutatingHttpClient(string script, int depth)
    {
        if (depth > 12 || !HttpClientCommand.IsMatch(script + " ")) return false;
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
            int client = HttpClientWordEnd(script, words);
            if (client >= 0)
            {
                string arguments = " " + script[client..i] + " ";
                if (HttpClientMutationFlags.Any(arguments.Contains)) return true;
            }
            words.Clear();
            if (comment) i = LineEnd(script, i) - 1;
        }
        return false;
    }

    /// <summary>End of the HTTP client word when the command runs one, else -1. The client has to be in
    /// command position: first, or after a keyword, a wrapper with its options, or an assignment.</summary>
    private static int HttpClientWordEnd(string script, List<(int start, int end)> words)
    {
        bool searching = false, wrapped = false, operand = false, afterOption = false;
        foreach (var (start, end) in words)
        {
            string word = script[start..end].Trim('"', '\'').TrimStart('@');
            if (word is "=" or "+=") { searching = wrapped = false; continue; }
            string name = word.Contains("://", StringComparison.Ordinal) ? "" : word[(word.LastIndexOfAny(['/', '\\']) + 1)..];
            if (name.EndsWith(".exe", StringComparison.Ordinal)) name = name[..^4];
            if (searching && name is not ("exec" or "-exec" or "-execdir")) continue;
            if (HttpClients.Contains(name)) return end;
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

    private static int DoubleQuoteEnd(string script, int start)
    {
        bool substitution = false; // inside a shell `command`, where a backtick is not PowerShell's escape
        for (int i = start + 1; i < script.Length; i++)
        {
            if (script[i] == '"') return i;
            if (script[i] == '\\') i++;
            else if (script[i] == '`')
            {
                if (!substitution && i + 1 < script.Length && script[i + 1] == '"') i++;
                else substitution = !substitution;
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

    private static string ViolationText(string reason) =>
        $"DESKTOP_INTERACTION_REQUIRED: the browser-first policy blocked {reason}. " +
               "Operate the live account through the first-party browser tool (open/navigate/inspect/click/fill/" +
               "type/select/check/scroll/wait/history/tabs; script is the bounded last resort on that same visible tab) " +
               "and the desktop OCR/input tool. These structured operations work without model vision. Shells are for " +
               "installs, files, diagnostics and ordinary CLI work, not a second Playwright/Selenium/headless/raw-CDP " +
               "browser. Retrieve email codes with klivemail op=wait_for_code, then enter them through the audited browser/desktop input path.";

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
