using System.Text;
using System.Text.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.KliveLLM;

/// <summary>What became of one tool call's arguments, as the model wrote them.</summary>
internal enum ToolArgumentState
{
    /// <summary>A JSON object; kept byte for byte.</summary>
    Valid,
    /// <summary>Written wrongly but with one possible meaning; rewritten as that JSON object.</summary>
    Repaired,
    /// <summary>The text ends before the object does. What is missing is unknown, so the call must not run.</summary>
    CutOff,
    /// <summary>Not an object and not one possible object. The call must not run.</summary>
    Unreadable,
}

/// <summary>
/// Tool-call arguments are text the model writes, and providers read that text back from the history on
/// every later request. One call with arguments that are not a JSON object made each of those requests a
/// 400, which rested the Steward for a quarter of an hour. So nothing enters a session's history here
/// that is not a JSON object: what has one possible meaning is rewritten, the rest is replaced by a note,
/// and the caller is told, so the call is never run on a guess.
/// </summary>
internal static class ToolCallArguments
{
    internal readonly record struct Reading(ToolArgumentState State, string Json, string? Problem)
    {
        internal bool CanRun => State is ToolArgumentState.Valid or ToolArgumentState.Repaired;
    }

    /// <summary>The property a replaced argument object holds, so the model can recognise its own call.</summary>
    internal const string PlaceholderProperty = "_arguments_not_valid_json";
    private const int PlaceholderChars = 240;

    /// <summary>"timeout=5" or "path: /tmp/x" ahead of the object: an argument that stands outside it.</summary>
    private static readonly System.Text.RegularExpressions.Regex NamedValue = new(@"[\w-]+\s*=\s*[^\s`{]|^\s*[\w-]+\s*:(?!//)\s*[^\s`{]+\s*$");

    /// <param name="finishReason">Why the reply ended; "length" means the output limit cut it off.</param>
    internal static Reading Read(string? raw, string? finishReason = null)
    {
        string text = (raw ?? "").Trim().TrimStart('\uFEFF').TrimStart();
        if (text.Length == 0) return finishReason == "length" ? CutOff(text, finishReason) : new Reading(ToolArgumentState.Valid, "{}", null);
        if (text == "null") return new Reading(ToolArgumentState.Repaired, "{}", null);

        if (IsObject(text)) return new Reading(ToolArgumentState.Valid, raw!.Contains('\uFEFF') ? text : raw, null);
        if (AsObject(text) is { } lenient) return new Reading(ToolArgumentState.Repaired, lenient, null);

        // The object sent as a string of JSON.
        if (text[0] == '"' && UnquotedOnce(text) is { } inner)
        {
            var within = Read(inner, finishReason);
            return within.State == ToolArgumentState.Valid ? within with { State = ToolArgumentState.Repaired } : within;
        }

        int start = text.IndexOf('{');
        if (start < 0)
            return Unusable(ToolArgumentState.Unreadable, text, "a tool call takes one JSON object, and these arguments are not one");
        int end = EndOfObject(text, start);
        if (end < 0) return CutOff(text, finishReason);

        string body = text[start..end], before = text[..start].Trim(), after = text[end..].Trim();
        // Words before the object, and fences, closing tags or a spare bracket after it, carry no arguments.
        // Anything that could be another argument does: dropping it would run a different call.
        bool surroundingsCarryNothing = before.IndexOfAny(['"', '}', '[']) < 0 && !NamedValue.IsMatch(before)
            && (after.Length == 0 || after[0] != ',' && after.IndexOfAny(['"', '{', ':']) < 0
                || SameObject(body, after));
        if (surroundingsCarryNothing && AsObject(body) is { } extracted)
            return new Reading(ToolArgumentState.Repaired, extracted, null);
        if (!surroundingsCarryNothing && AsObject(body) != null)
            return Unusable(ToolArgumentState.Unreadable, text, after.StartsWith('{')
                ? "more than one JSON object was sent for one call. Make one call for each"
                : "there is more text around the JSON object, which may be part of the arguments");
        return Unusable(ToolArgumentState.Unreadable, text, ParserComplaint(body));
    }

    /// <summary>
    /// Splits a reply's calls into what the history keeps (always sendable) and what the caller gets. A call
    /// that cannot run keeps its own text for a caller that reads cut-off answers itself, and carries
    /// <see cref="HFWrapper.HFToolCall.ArgumentsProblem"/>.
    /// </summary>
    internal static (List<HFWrapper.HFToolCall>? History, List<HFWrapper.HFToolCall>? Caller, List<string> Notes) Settle(
        List<HFWrapper.HFToolCall>? calls, string? finishReason)
    {
        var notes = new List<string>();
        if (calls is not { Count: > 0 }) return (calls, calls, notes);
        var history = new List<HFWrapper.HFToolCall>(calls.Count);
        var caller = new List<HFWrapper.HFToolCall>(calls.Count);
        foreach (var call in calls)
        {
            if (call == null) continue;
            string id = string.IsNullOrWhiteSpace(call.id) ? NewId() : call.id;
            // The output limit cuts off what was written last. An empty call before that is one without arguments.
            var reading = Read(call.function?.arguments, ReferenceEquals(call, calls[^1]) ? finishReason : null);
            if (reading.State == ToolArgumentState.Valid && ReferenceEquals(id, call.id) && IsSendableName(call.function?.name)
                && ReferenceEquals(reading.Json, call.function!.arguments))
            {
                history.Add(call);
                caller.Add(call);
                continue;
            }
            history.Add(Copy(call, id, SendableName(call.function?.name), reading.Json, null));
            caller.Add(Copy(call, id, call.function?.name ?? "",
                reading.State == ToolArgumentState.Repaired ? reading.Json : call.function?.arguments ?? "", reading.Problem));
            if (reading.State != ToolArgumentState.Valid)
                notes.Add($"{call.function?.name ?? "a tool"}: {(reading.CanRun ? "arguments repaired" : "call refused, " + reading.Problem)}");
        }
        return (history, caller, notes);
    }

    /// <summary>
    /// Puts right a history a provider refuses: arguments that are not an object, calls without an id or a
    /// sendable name, calls nobody answered and answers to calls that are gone. Null when there is nothing
    /// to put right, else what was.
    /// </summary>
    internal static string? HealHistory(List<HFWrapper.HFMessage> messages)
    {
        int arguments = 0, unanswered = 0, orphans = 0;
        var open = new Dictionary<string, string?>(StringComparer.Ordinal); // call id → tool name, not answered yet
        for (int i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            if (message.role == "tool")
            {
                if (!string.IsNullOrEmpty(message.tool_call_id) && open.Remove(message.tool_call_id)) continue;
                messages[i] = new HFWrapper.HFMessage
                {
                    role = "user",
                    content = $"(Result of an earlier {message.name ?? "tool"} call.)\n{HFWrapper.ContentToText(message.content)}",
                };
                orphans++;
                continue;
            }
            i += AnswerOpenCalls(i);
            if (message.role != "assistant" || message.tool_calls is not { Count: > 0 } calls) continue;

            var (history, _, _) = Settle(calls, null);
            if (history!.Count != calls.Count || history.Where((call, n) => !ReferenceEquals(call, calls[n])).Any())
            {
                arguments++;
                messages[i] = message = new HFWrapper.HFMessage
                {
                    role = message.role, content = message.content, name = message.name, tool_call_id = message.tool_call_id,
                    tool_calls = history.Count == 0 ? null : history, GemmaTextualToolTurn = message.GemmaTextualToolTurn,
                };
            }
            foreach (var call in history) open[call.id] = call.function?.name;
        }
        AnswerOpenCalls(messages.Count);
        if (arguments + unanswered + orphans == 0) return null;
        return $"{arguments} turn(s) with arguments that were not JSON, {unanswered} call(s) without a result, {orphans} result(s) without a call";

        int AnswerOpenCalls(int at)
        {
            int added = open.Count;
            foreach (var (id, name) in open)
                messages.Insert(at++, new HFWrapper.HFMessage
                {
                    role = "tool", tool_call_id = id, name = name,
                    content = "No result was recorded for this call. Check what it did before you repeat it.",
                });
            open.Clear();
            unanswered += added;
            return added;
        }
    }

    private static HFWrapper.HFToolCall Copy(HFWrapper.HFToolCall call, string id, string name, string arguments, string? problem) => new()
    {
        id = id,
        type = string.IsNullOrWhiteSpace(call.type) ? "function" : call.type,
        function = new HFWrapper.HFFunctionCall { name = name, arguments = arguments },
        GemmaAuthoredName = call.GemmaAuthoredName,
        ArgumentsProblem = problem,
    };

    private static string NewId() => "call_" + Guid.NewGuid().ToString("N")[..16];

    private static bool IsSendableName(string? name) => name is { Length: > 0 and <= 128 }
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ':');

    private static string SendableName(string? name)
    {
        if (IsSendableName(name)) return name!;
        string clean = new((name ?? "").Take(64).Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        return clean.Length == 0 ? "unnamed_tool" : clean;
    }

    private static Reading CutOff(string text, string? finishReason)
    {
        bool limit = finishReason?.Trim().ToLowerInvariant() is "length" or "max_tokens";
        return Unusable(ToolArgumentState.CutOff, text, limit
            ? $"the reply reached its output limit and the arguments were cut off after {text.Length:N0} characters. " +
              "Send less in one call: write a long file or script in several parts"
            : $"the arguments stop before the JSON object is closed, after {text.Length:N0} characters. Send the whole call again");
    }

    private static Reading Unusable(ToolArgumentState state, string text, string problem)
    {
        string start = text.Length <= PlaceholderChars ? text : text[..PlaceholderChars] + "…";
        return new Reading(state, JsonSerializer.Serialize(new Dictionary<string, string> { [PlaceholderProperty] = start }, Relaxed),
            problem.TrimEnd('.') + ".");
    }

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Whether providers read this text as a JSON object, by the strict rules they use.</summary>
    private static bool IsObject(string text)
    {
        if (text[0] != '{') return false;
        try
        {
            using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 256 });
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>The object this text means when the slip is one of form only: a trailing comma, a raw line
    /// break in a string, single quotes, Python's literals. Null when it does not read as one whole object.</summary>
    private static string? AsObject(string text)
    {
        if (text.Length == 0 || text[0] != '{') return null;
        try
        {
            if (WithoutPythonLiterals(text) is not { } plain) return null;
            using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(plain))
            {
                DateParseHandling = Newtonsoft.Json.DateParseHandling.None,
                FloatParseHandling = Newtonsoft.Json.FloatParseHandling.Decimal,
                MaxDepth = 256,
            };
            var read = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            while (reader.Read())
                if (reader.TokenType != Newtonsoft.Json.JsonToken.Comment) return null; // more than one value
            string json = read.ToString(Newtonsoft.Json.Formatting.None);
            return IsObject(json) ? json : null;
        }
        catch (Exception ex) when (ex is Newtonsoft.Json.JsonException or OverflowException or ArgumentException or FormatException) { return null; }
    }

    /// <summary>The text with True, False and None outside strings as JSON writes them. Null when it holds a
    /// number with a leading zero, which the lenient reader would take for octal.</summary>
    private static string? WithoutPythonLiterals(string text)
    {
        var output = new StringBuilder(text.Length);
        char quote = '\0';
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                output.Append(c);
                if (c == '\\' && i + 1 < text.Length) output.Append(text[++i]);
                else if (c == quote) quote = '\0';
                continue;
            }
            if (c is '"' or '\'') quote = c;
            if (!char.IsAsciiLetterOrDigit(c)) { output.Append(c); continue; }
            int end = i;
            while (end < text.Length && (char.IsAsciiLetterOrDigit(text[end]) || text[end] is '_' or '.')) end++;
            string word = text[i..end];
            if (word.Length > 1 && word[0] == '0' && char.IsAsciiDigit(word[1])) return null;
            output.Append(word switch { "True" => "true", "False" => "false", "None" => "null", _ => word });
            i = end - 1;
        }
        return output.ToString();
    }

    private static string? UnquotedOnce(string text)
    {
        try { return JsonSerializer.Deserialize<string>(text); }
        catch (JsonException) { return null; }
    }

    /// <summary>Index just past the brace that closes the object starting at <paramref name="start"/>, or -1
    /// when the text ends first.</summary>
    private static int EndOfObject(string text, int start)
    {
        int depth = 0;
        bool inString = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (c == '\\') i++;
                else if (c == '"') inString = false;
                continue;
            }
            if (c == '"') inString = true;
            else if (c is '{' or '[') depth++;
            else if (c is '}' or ']' && --depth == 0) return i + 1;
        }
        return -1;
    }

    /// <summary>Whether what follows the object is the same object again: some routes send a call's arguments twice.</summary>
    private static bool SameObject(string body, string after)
    {
        try { return after.StartsWith('{') && JToken.DeepEquals(JObject.Parse(body), JObject.Parse(after)); }
        catch (Newtonsoft.Json.JsonException) { return false; }
    }

    private static string ParserComplaint(string body)
    {
        try { using var _ = JsonDocument.Parse(body); }
        catch (JsonException ex)
        {
            string where = ex.LineNumber is { } line && ex.BytePositionInLine is { } position ? $" at line {line + 1}, position {position + 1}" : "";
            return $"the arguments are not valid JSON{where}. Inside a string, write a quotation mark as \\\" and a backslash as \\\\";
        }
        return "the arguments are not valid JSON";
    }
}
