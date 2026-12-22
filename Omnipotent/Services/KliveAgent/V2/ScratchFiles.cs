using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// Whether a delete <see cref="ActionPolicy"/> found in a command or script only tidies named files in the system's
/// temp folder. That is part of the work, not data being deleted. Anything it can't follow counts as data.
/// </summary>
internal static class ScratchFiles
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    private static readonly Regex DeleteCall = new(@"\G(?:File|Directory)\.Delete\s*\(", Options);
    private static readonly Regex DeleteCommand = new(@"^(?<verb>Remove-Item|Clear-Content|rmdir|rm|rd|del|erase)\b(?<args>(?:""[^""]*""|'[^']*'|[^;|&\r\n""'])*)(?![""'])", Options);
    private static readonly Regex OptionWithValue = new(@"\s-(?:ErrorAction|EA|Include|Exclude|Filter)\s+\S+", Options);
    private static readonly Regex Token = new(@"(?:""[^""]*""|'[^']*'|[^\s""'])+", Options);
    private static readonly Regex NoTarget = new(@"^(?:-.*|\d?>{1,2}(?:\$null|/dev/null)?|/dev/null|\$null|[)}]+)$", Options);
    private static readonly Regex Switch = new(@"^/\w$", Options);

    private static readonly Regex Variable = new(@"^(?<sigil>\$\{?|\{)?(?<name>\w+)\}?$", Options);
    private static readonly Regex InVariable = new(@"^(?:\$\{?|\{)(?<name>\w+)\}?(?<rest>[\\/].*)$", Options);
    private static readonly Regex TempName = new(@"^te?mp(?:_?(?:file|path|dir|folder|name))*\d*$", Options);
    private static readonly Regex MakesTempFile = new(@"^(?:(?:[\w.]+\.)?Path\.GetTempFileName\(\)|\[(?:System\.)?IO\.Path\]::GetTempFileName\(\)|New-TemporaryFile|\$\(mktemp(?:\s+-d)?\)"
        + @"|(?:[\w.]+\.)?Directory\.CreateTempSubdirectory\([^()]*\)(?:\.FullName)?)$", Options);
    private static readonly Regex GetTempPath = new(@"^(?:[\w.]+\.)?Path\.GetTempPath\(\)(?:\s*\+(?<rest>.+))?$", Options);
    private static readonly Regex Combined = new(@"^(?:(?:[\w.]+\.)?Path\.(?:Combine|Join)\((?<base>[\w.]+(?:\(\))?)\s*,(?<rest>.+)\)|\(?Join-Path\s+(?<base>\S+)\s+(?<rest>[^()]+)\)?)$", Options);
    private static readonly Regex Literal = new(@"^[@$]*([""'`])(?<path>[^""'`]*)\1$", Options);
    private static readonly Regex TempFolder = new(@"^(?:/tmp|/var/tmp|%TE?MP%|\$env:TE?MP|\$\{env:TE?MP\})(?<rest>[\\/].*)?$", Options);
    private static readonly Regex Rooted = new(@"(?:^\s*|[""'`])(?:[\\/]|[A-Za-z]:)", Options);

    /// <param name="at">Where the delete starts in <paramref name="text"/>.</param>
    /// <param name="isShell">The text is a shell command; otherwise a script, whose commands are in its string literals.</param>
    public static bool Only(string text, int at, bool isShell)
    {
        if (isShell) return CommandOnly(text[at..], text);
        if (DeleteCall.Match(text, at) is { Success: true } call) return InTemp(FirstArgument(text, at + call.Length), text, shell: false);
        foreach (Match literal in ActionPolicy.StringLiteral.Matches(text))
            if (literal.Groups["t"] is var content && at >= content.Index && at < content.Index + content.Length)
                return CommandOnly(content.Value[(at - content.Index)..], text);
        return false;
    }

    private static bool CommandOnly(string command, string text)
    {
        if (DeleteCommand.Match(command) is not { Success: true } match) return false;
        bool cmd = match.Groups["verb"].Value.ToLowerInvariant() is "rmdir" or "rd" or "del" or "erase";
        var targets = Token.Matches(OptionWithValue.Replace(match.Groups["args"].Value, " ")).Select(t => t.Value)
            .Where(t => !NoTarget.IsMatch(t) && !(cmd && Switch.IsMatch(t))).SelectMany(t => t.Split(',', StringSplitOptions.RemoveEmptyEntries)).ToList();
        return targets.Count > 0 && targets.All(t => InTemp(t, text, shell: true));
    }

    /// <summary>Whether a path expression names something in the temp folder: a literal path, a call that makes a temp
    /// path, or a variable the text only ever sets to one.</summary>
    private static bool InTemp(string expression, string text, bool shell, bool folderItself = false, int depth = 0)
    {
        expression = expression.Trim();
        if (depth > 5 || expression.Contains("..", StringComparison.Ordinal)) return false;
        if (MakesTempFile.IsMatch(expression)) return true;
        if (GetTempPath.Match(expression) is { Success: true } made) return made.Groups["rest"].Success ? Names(made.Groups["rest"].Value) : folderItself;
        if (Combined.Match(expression) is { Success: true } joined)
            return Names(joined.Groups["rest"].Value) && !Rooted.IsMatch(joined.Groups["rest"].Value)
                && InTemp(joined.Groups["base"].Value, text, shell || joined.Groups["base"].Value.StartsWith('$'), folderItself: true, depth + 1);
        if (Variable.Match(expression) is { Success: true } variable && (!shell || variable.Groups["sigil"].Success))
            return VariableInTemp(variable.Groups["name"].Value, text, folderItself, depth);

        string path = Literal.Match(expression) is { Success: true } literal ? literal.Groups["path"].Value.Replace(@"\\", @"\") : shell ? expression : "";
        if (path.Contains("$(", StringComparison.Ordinal) || path.Contains('`')) return false;
        if (path != expression && Variable.Match(path) is { Success: true } quoted && quoted.Groups["sigil"].Success)
            return VariableInTemp(quoted.Groups["name"].Value, text, folderItself, depth);
        if (InVariable.Match(path) is { Success: true } under)
            return Names(under.Groups["rest"].Value) && VariableInTemp(under.Groups["name"].Value, text, folderItself: true, depth);
        return TempFolder.Match(path) is { Success: true } folder && (folderItself || Names(folder.Groups["rest"].Value));
    }

    private static bool VariableInTemp(string name, string text, bool folderItself, int depth)
    {
        string word = Regex.Escape(name);
        // Set some other way: a loop or lambda variable, a parameter.
        if (Regex.IsMatch(text, $@"\b{word}\s*=>|\b{word}\s+(?:in|of)\b|\b(?:var|string\??|let|const)\s+{word}\b(?!\s*[=;])", RegexOptions.IgnoreCase)) return false;
        var values = Regex.Matches(text, $@"(?<![\w.-]){word}\s*\+?=(?![=>])\s*(?<value>[^;\r\n&|]+)", RegexOptions.IgnoreCase)
            .Select(m => m.Groups["value"].Value.Trim()).Where(v => v is not ("null" or "$null" or "\"\"" or "''")).ToList();
        // Kept from an earlier script or command, it goes by its name.
        return values.Count == 0 ? TempName.IsMatch(name) : values.All(v => InTemp(v, text, shell: v.StartsWith('/') || v.StartsWith('$'), folderItself, depth + 1));
    }

    /// <summary>Something in the folder by name: "/tmp/*" is everybody's files.</summary>
    private static bool Names(string rest) => rest.Any(char.IsLetterOrDigit);

    private static string FirstArgument(string text, int from)
    {
        int depth = 0;
        for (int i = from; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '"' or '\'' or '`')
            {
                int end = text.IndexOf(c, i + 1);
                if (end < 0) return "";
                i = end;
            }
            else if (c == '(') depth++;
            else if (c == ')' && depth-- == 0 || c == ',' && depth == 0) return text[from..i];
        }
        return "";
    }
}
