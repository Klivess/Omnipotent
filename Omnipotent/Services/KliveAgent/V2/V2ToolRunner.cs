using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>What one tool call produced. A held action is not run: the engine asks Klives, except that one marked
/// <paramref name="HoldsOnlyInteractive"/> is refused with its reason in a background run, which goes on.
/// <paramref name="TimedOut"/>: the call itself ran out of time (for the speed record only).</summary>
internal sealed record ToolOutcome(bool Success, string Text, long ElapsedMs, AgentScriptResult? Script = null, string? HeldReason = null,
    byte[]? Frame = null, string? WallKey = null, bool OutsideContent = false, bool HoldsOnlyInteractive = false, bool TimedOut = false);

/// <summary>
/// Runs v2's tools. Each returns its whole output (the engine stores it and shows a view). Actions pass the
/// policy first: a route, a script or a shell command that deletes, spends or messages without the request
/// asking for it comes back held, and is not run.
/// </summary>
internal sealed class V2ToolRunner
{
    private readonly KliveAgent agent;
    private readonly KliveAgentV2Runtime runtime;
    private readonly ScriptGlobals globals;
    private readonly KliveAgentScriptEngine.ScriptExecutionSession? scripts;
    private readonly AgentResultStore results;
    private readonly Func<ActionKinds> allowed;
    private readonly string conversationId;
    private readonly CancellationToken cancellationToken;
    private bool readOutside;

    private void MarkOutside()
    {
        readOutside = true;
        if (globals?.Authority is { } authority) authority.ReadOutside = true;   // what a task it schedules may do goes by this
        if (globals?.RunControl is { } run) run.ReadOutside = true;   // and so does the run that continues it after a restart
    }

    public V2ToolRunner(KliveAgent agent, KliveAgentV2Runtime runtime, ScriptGlobals globals, KliveAgentScriptEngine.ScriptExecutionSession? scripts,
        AgentResultStore results, Func<ActionKinds> allowed, string conversationId, CancellationToken cancellationToken)
    {
        this.agent = agent;
        this.runtime = runtime;
        this.globals = globals;
        this.scripts = scripts;
        this.results = results;
        this.allowed = allowed;
        this.conversationId = conversationId;
        this.cancellationToken = cancellationToken;
        // A continuation starts with the notes of the interrupted run, which can quote what that run read.
        readOutside = globals?.RunLedger is { IsEmpty: false };
    }

    /// <summary>Whether outside text came with the request itself (files attached to it, a brief that quotes scraped
    /// text), so what the run saves is unreviewed from its first call.</summary>
    public bool StartsWithOutsideContent { init => readOutside |= value; }

    /// <summary>Outside text reached the run without a call of its own (someone else wrote to it while it works).</summary>
    internal void NoteOutsideContent() => MarkOutside();

    private static JObject Args(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JObject();
        try { return JToken.Parse(json) as JObject ?? new JObject(); }
        catch (JsonException) { return new JObject(); }
    }

    private static string? S(JObject a, string name) => a[name]?.Type == JTokenType.String ? (string?)a[name] : a[name]?.ToString(Formatting.None);
    private static int I(JObject a, string name, int fallback) => a[name]?.Type is JTokenType.Integer or JTokenType.Float ? (int)a[name]! : int.TryParse(S(a, name), out int v) ? v : fallback;
    private static bool B(JObject a, string name) => a[name]?.Type == JTokenType.Boolean ? (bool)a[name]! : string.Equals(S(a, name), "true", StringComparison.OrdinalIgnoreCase);

    public async Task<ToolOutcome> RunAsync(string tool, string? argumentsJson)
    {
        var a = Args(argumentsJson);
        var timer = Stopwatch.StartNew();
        ToolOutcome? outcome = null;
        try { return outcome = await RunCoreAsync(tool, a, timer); }
        finally { RecordTime(tool, a, timer.ElapsedMilliseconds, outcome); }
    }

    /// <summary>Keeps how long the call took (<see cref="KliveAgent.V2ToolSpeed"/>), and names it among the slow ones after
    /// a minute. Only the tool, its operation, the time and how it ended: no arguments, results or errors.</summary>
    private void RecordTime(string tool, JObject a, long elapsedMs, ToolOutcome? outcome)
    {
        try
        {
            if (agent?.V2ToolSpeed is not { } speed || V2ToolTimes.OutcomeOf(outcome, cancellationToken.IsCancellationRequested) is not { } ended
                || !V2Tools.Definitions.Any(t => t.function.name == tool)) return;
            string? operation = V2ToolTimes.OperationOf(tool, a, runtime?.BuiltCatalog);
            speed.RecordOperation(V2ToolTimes.Prefix + tool, operation, elapsedMs, ended);
            if (elapsedMs >= KliveAgentBrain.SlowToolMs && ended != ToolCallOutcome.Stopped)
                agent.Stats?.RecordSlowTool(V2ToolTimes.Prefix + tool, operation, elapsedMs, timedOut: ended == ToolCallOutcome.Overran);
        }
        catch { /* a figure for the statistics page never costs the run its result */ }
    }

    private async Task<ToolOutcome> RunCoreAsync(string tool, JObject a, Stopwatch timer)
    {
        try
        {
            var outcome = tool switch
            {
                V2Tools.Find => await FindAsync(a, timer),
                V2Tools.Describe => await DescribeAsync(a, timer),
                V2Tools.CallRoute => await CallRouteAsync(a, timer),
                V2Tools.ServiceOp => await ServiceOpAsync(a, timer),
                V2Tools.RunCSharp => await RunCSharpAsync(a, timer),
                V2Tools.Inspect => await InspectAsync(a, timer),
                V2Tools.ReadResult => new ToolOutcome(true, results.Read(S(a, "id") ?? "", S(a, "select"), S(a, "where"), I(a, "page", 1), I(a, "pageSize", 50)), timer.ElapsedMilliseconds),
                V2Tools.Shell => await ShellAsync(a, timer),
                V2Tools.Computer => await ComputerAsync(a, timer),
                V2Tools.Web => await NativeAsync(S(a, "action") == "fetch" ? "web_fetch" : "web_search", a, timer),
                V2Tools.Memory => await MemoryAsync(a, timer),
                V2Tools.AgentTool => await AgentToolAsync(a, timer),
                _ => new ToolOutcome(false, $"There is no tool called \"{tool}\". The tools are: {string.Join(", ", V2Tools.Definitions.Select(t => t.function.name))}.", 0),
            };
            // Recalled memories a run outside saved are outside text too.
            bool outside = outcome.HeldReason == null && (ReadsOutside(tool, a)
                           || outcome.Text.Contains(V2Knowledge.UnreviewedLabel, StringComparison.Ordinal)
                           || (tool is V2Tools.Find or V2Tools.Memory && outcome.Text.Contains("#" + V2Knowledge.UnreviewedTag, StringComparison.OrdinalIgnoreCase)));
            if (outside) MarkOutside();
            outcome = outcome with { Text = Masked(outcome.Text) };
            return outside ? outcome with { OutsideContent = true } : outcome;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            bool outside = ReadsOutside(tool, a);
            if (outside) MarkOutside();
            return new ToolOutcome(false, Masked($"{tool} failed: {ex.GetType().Name}: {ex.Message}"), timer.ElapsedMilliseconds, OutsideContent: outside,
                TimedOut: ex is TimeoutException or OperationCanceledException);
        }
    }

    /// <summary>A result as the model may see it: a stored secret in it is replaced, as on v1.</summary>
    private string Masked(string text)
    {
        try { return agent?.SecretGuard.MaskText(text) ?? text; }
        catch { return text; }
    }

    /// <summary>The outcome of a check that did not allow the action; null when it did.</summary>
    private static ToolOutcome? Stopped(PolicyDecision decision, Stopwatch timer) => decision.Verdict switch
    {
        PolicyVerdict.Refuse => new ToolOutcome(false, $"Not run: {decision.Reason}.", timer.ElapsedMilliseconds),
        PolicyVerdict.Hold => new ToolOutcome(false, $"Held for Klives: {decision.Reason}.", timer.ElapsedMilliseconds, HeldReason: decision.Reason, HoldsOnlyInteractive: true),
        _ => null,
    };

    private static readonly Regex HostShellReads = new(
        @"\b(iwr|irm|curl|wget|Invoke-WebRequest|Invoke-RestMethod|Start-BitsTransfer|DownloadString|DownloadFile|WebClient|HttpClient|Get-Content|gc|cat|type|more|findstr|Select-String|sls|Import-Csv|ReadAll\w*|ReadLines|git|ssh|python\d*|py|node|Get-WinEvent|Get-EventLog)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex OutsideSource = new(
        @"mail|messag|chat|discord|omniscience|scrap|research|paper|news|feed|rss|tumblr|omnigram|instagram|telegram|omnidefence|demiurge|meme|reddit|twitter|comment|inbox|kliverag|knowledge|klivecloud|web|browser|sms|attachment|conversation|alpha(?!b|num)|files?/|download",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScriptReads = new(
        @"Http|WebClient|WebRequest|Download|ReadAll|ReadLines|File\.Open|StreamReader|Fetch",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly HashSet<string> OutsideHelpers = new(StringComparer.Ordinal)
    {
        "klivemail_wait_for_email", "klivemail_list_messages", "klivemail_get_message",
        "read_file", "read_data_file", "grep", "search_knowledge", "read_knowledge_doc",
    };

    /// <summary>Whether a call brings back text that someone other than Klives could have written: web pages, mail,
    /// chats and scraped content, files, the desktop. Generous on purpose: a wrong "yes" only fences a result
    /// and keeps what the run learned out of later prompts until Klives keeps it.</summary>
    internal static bool ReadsOutside(string tool, JObject a) => tool switch
    {
        V2Tools.Web or V2Tools.Computer => true,
        V2Tools.Shell => string.Equals(S(a, "target"), "desktop", StringComparison.OrdinalIgnoreCase) || HostShellReads.IsMatch(S(a, "command") ?? ""),
        V2Tools.AgentTool => OutsideHelpers.Contains(S(a, "name") ?? ""),
        V2Tools.CallRoute => OutsideSource.IsMatch(S(a, "path") ?? ""),
        V2Tools.ServiceOp => OutsideSource.IsMatch((S(a, "service") ?? "") + " " + (S(a, "op") ?? "")),
        V2Tools.Inspect => OutsideSource.IsMatch((S(a, "target") ?? "") + " " + (S(a, "path") ?? "")),
        V2Tools.RunCSharp => !B(a, "compileOnly") && (ScriptReads.IsMatch(S(a, "code") ?? "") || OutsideSource.IsMatch(S(a, "code") ?? "")),
        _ => false,
    };

    private async Task<ToolOutcome> FindAsync(JObject a, Stopwatch timer)
    {
        string query = S(a, "query") ?? "";
        var catalog = await runtime.GetCatalogAsync(cancellationToken);
        var hits = catalog.Find(query, S(a, "kinds"));
        var sb = new StringBuilder();
        foreach (var hit in hits) sb.AppendLine($"{hit.Id}  —  {hit.Summary}");
        string memories = await SafeNative("recall_memories", new JObject { ["query"] = query, ["maxResults"] = 5 });
        if (!string.IsNullOrWhiteSpace(memories) && !memories.Contains("No memories", StringComparison.OrdinalIgnoreCase))
            sb.AppendLine().AppendLine("From memory:").AppendLine(memories.Trim());
        if (sb.Length == 0) sb.Append($"Nothing matches \"{query}\". Try other words, or describe a service (describe id:\"service:<Name>\").");
        return new ToolOutcome(true, sb.ToString().TrimEnd(), timer.ElapsedMilliseconds);
    }

    private async Task<string> SafeNative(string tool, JObject args)
    {
        try { return await KliveAgentBrain.DispatchNativeToolAsync(globals, tool, args.ToString(Formatting.None)); }
        catch (Exception ex) { return $"{tool} failed: {ex.Message}"; }
    }

    private async Task<ToolOutcome> DescribeAsync(JObject a, Stopwatch timer)
    {
        string id = S(a, "id") ?? "";
        if (id.Equals("computer", StringComparison.OrdinalIgnoreCase) || id.StartsWith("computer_", StringComparison.OrdinalIgnoreCase))
        {
            var tools = KliveAgentComputer.BuildContainerToolDefinitions(visionEnabled: true);
            if (id.StartsWith("computer_", StringComparison.OrdinalIgnoreCase) && tools.FirstOrDefault(t => t.function.name == id) is { } one)
                return new ToolOutcome(true, $"{one.function.name}: {one.function.description}\nArguments: {JsonConvert.SerializeObject(one.function.parameters)}", timer.ElapsedMilliseconds);
            var sb = new StringBuilder("Your desktop's tools (call computer tool:\"<name>\" args:{…}; describe id:\"computer_<name>\" for one tool's arguments). "
                + "computer_browser_action and computer_cdp drive the browser by its page structure, which is more reliable than clicking pixels.\n");
            foreach (var tool in tools)
            {
                string description = tool.function.description ?? "";
                int stop = description.IndexOf(". ", StringComparison.Ordinal);
                sb.AppendLine($"{tool.function.name} — {(stop > 0 ? description[..(stop + 1)] : description)}");
            }
            return new ToolOutcome(true, sb.ToString().TrimEnd(), timer.ElapsedMilliseconds);
        }
        var catalog = await runtime.GetCatalogAsync(cancellationToken);
        return new ToolOutcome(true, catalog.Describe(id, I(a, "page", 1)), timer.ElapsedMilliseconds);
    }

    private async Task<ToolOutcome> CallRouteAsync(JObject a, Stopwatch timer)
    {
        string method = (S(a, "method") ?? "GET").Trim().ToUpperInvariant();
        string path = S(a, "path") ?? "";
        var catalog = await runtime.GetCatalogAsync(cancellationToken);
        var route = catalog.Route(method, path);
        if (route == null)
        {
            var near = catalog.NearRoutes(path);
            return new ToolOutcome(false, $"There is no route {method} {OmniCatalog.NormalizePath(path)}."
                + (near.Count > 0 ? " Closest real routes: " + string.Join(", ", near) + "." : " find will list routes by what they do."), timer.ElapsedMilliseconds);
        }
        if (method != "GET" && route.Path.Equals("/kliveagent/memories/add", StringComparison.OrdinalIgnoreCase))
            return new ToolOutcome(false, "Not called: this route saves a memory as Klives's own. Save yours with memory action:\"remember\".", timer.ElapsedMilliseconds);
        var decision = ActionPolicy.ForRoute(route, allowed());
        if (decision.Verdict == PolicyVerdict.Refuse) return new ToolOutcome(false, $"Not called: {decision.Reason}.", timer.ElapsedMilliseconds);
        if (decision.Verdict == PolicyVerdict.Hold) return new ToolOutcome(false, $"Held for Klives: {decision.Reason}.", timer.ElapsedMilliseconds, HeldReason: decision.Reason);

        var response = await runtime.Routes.CallAsync(method, path.StartsWith('/') ? path : "/" + path, a["query"] as JObject, a["body"], TimeSpan.FromMinutes(5), cancellationToken);
        string text = $"HTTP {response.Status}\n{response.Text}";
        string? wall = response.Ok ? null : $"{route.Id}#{response.Status}";
        return new ToolOutcome(response.Ok, text, timer.ElapsedMilliseconds, WallKey: wall);
    }

    /// <summary>A typed operation, by service key or by the v1 tool name a brief uses ("omnitrader_research op=paper_get").
    /// The policy decides on ops that change state; one it allows runs without the bridge asking Klives again.</summary>
    private async Task<ToolOutcome> ServiceOpAsync(JObject a, Stopwatch timer)
    {
        string service = (S(a, "service") ?? "").Trim();
        string op = (S(a, "op") ?? "").Trim();
        var args = a["args"] as JObject ?? new JObject();
        var registry = ServiceTools.OmniToolRegistry.Shared;
        bool isTool = registry.IsServiceTool(service);
        var operation = isTool ? registry.FindOnTool(service, op) : registry.FindOnService(service, op);
        if (operation != null)
        {
            var decision = ActionPolicy.ForOperation(operation.ToolName, operation.Op, operation.Mutating, operation.Destructive, allowed());
            if (decision.Verdict == PolicyVerdict.Refuse) return new ToolOutcome(false, $"Not run: {decision.Reason}.", timer.ElapsedMilliseconds);
            if (decision.Verdict == PolicyVerdict.Hold) return new ToolOutcome(false, $"Held for Klives: {decision.Reason}.", timer.ElapsedMilliseconds, HeldReason: decision.Reason);
        }
        using (KliveAgentServiceTools.PreApprove())
        {
            if (isTool)
            {
                var payload = (JObject)args.DeepClone();
                payload["op"] = op;
                return await NativeAsync(service, payload, timer);
            }
            return await NativeAsync("omniservice", new JObject { ["op"] = "call", ["service"] = service, ["method"] = op, ["args"] = args }, timer);
        }
    }

    private async Task<ToolOutcome> RunCSharpAsync(JObject a, Stopwatch timer)
    {
        string code = S(a, "code") ?? "";
        if (scripts == null) return new ToolOutcome(false, "The C# script host is not available on this server.", 0);
        var decision = ActionPolicy.ForScript(code, allowed());
        if (decision.Verdict == PolicyVerdict.Refuse) return new ToolOutcome(false, $"Not run: {decision.Reason}.", timer.ElapsedMilliseconds);
        if (decision.Verdict == PolicyVerdict.Hold) return new ToolOutcome(false, $"Held for Klives: {decision.Reason}.", timer.ElapsedMilliseconds, HeldReason: decision.Reason);

        if (Stopped(ForScriptHelpers(code, allowed(), readOutside || ReadsOutside(V2Tools.RunCSharp, a)), timer) is { } stopped) return stopped;

        if (B(a, "compileOnly"))
        {
            var (_, repairs, errors) = KliveAgentScriptEngine.ScriptExecutionSession.CompileOnly(null, code, autoRepair: true);
            string report = errors.Count == 0 ? "Compiles." + (repairs.Count > 0 ? " (with fixes: " + string.Join("; ", repairs) + ")" : "")
                : "Does not compile:\n" + string.Join("\n", errors);
            return new ToolOutcome(errors.Count == 0, report, timer.ElapsedMilliseconds);
        }
        // Before it runs: the same script can read a page and schedule a task from it.
        if (ReadsOutside(V2Tools.RunCSharp, a)) MarkOutside();
        int seconds = Math.Clamp(I(a, "timeoutSeconds", 60), 1, 900);
        var result = await scripts.ExecuteAsync(code, TimeSpan.FromSeconds(seconds));
        string text = result.Success
            ? (string.IsNullOrWhiteSpace(result.Output) ? "(ran; printed nothing — Log(x) prints)" : result.Output)
            : (result.ErrorMessage ?? "failed") + (string.IsNullOrWhiteSpace(result.Output) ? "" : "\nOutput before the error:\n" + result.Output);
        if (result.SessionNote is { Length: > 0 } note) text += "\n" + note;
        return new ToolOutcome(result.Success, text, timer.ElapsedMilliseconds, result);
    }

    private async Task<ToolOutcome> InspectAsync(JObject a, Stopwatch timer)
    {
        string target = S(a, "target") ?? "";
        object? value;
        if (target.StartsWith("service:", StringComparison.OrdinalIgnoreCase))
        {
            var catalog = await runtime.GetCatalogAsync(cancellationToken);
            var entry = catalog.Service(target);
            value = entry == null ? null : agent.GetActiveServices().FirstOrDefault(s => s.GetType() == entry.Type);
            if (value == null) return new ToolOutcome(false, $"No running service \"{target[8..]}\".", timer.ElapsedMilliseconds);
        }
        else
        {
            var stored = results.Get(target);
            if (stored == null) return new ToolOutcome(false, "inspect takes service:<Name> or the id of an earlier result.", timer.ElapsedMilliseconds);
            value = stored.Json ?? (object)stored.Text;
        }
        string path = S(a, "path") ?? "";
        foreach (string segment in path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (value == null) break;
            value = ReadMember(value, segment);
        }
        return new ToolOutcome(true, DescribeValue(value, I(a, "page", 1)), timer.ElapsedMilliseconds);
    }

    private static object? ReadMember(object value, string member)
    {
        if (value is JToken token) return token[member];
        if (value is IDictionary dictionary && dictionary.Contains(member)) return dictionary[member];
        // Public members only: a service's private fields hold its credentials.
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;
        for (var type = value.GetType(); type != null; type = type.BaseType)
        {
            if (type.GetProperty(member, flags) is { GetMethod: not null } property && property.GetIndexParameters().Length == 0) return property.GetValue(value);
            if (type.GetField(member, flags) is { } field) return field.GetValue(value);
        }
        throw new MissingMemberException($"{value.GetType().Name} has no public member \"{member}\". inspect it without path to see its members.");
    }

    /// <summary>A value's members and their current values (never calling methods), or a collection's items, paged.</summary>
    internal static string DescribeValue(object? value, int page = 1)
    {
        if (value == null) return "null";
        if (value is string s) return s.Length <= 4000 ? s : s[..4000] + $"…({s.Length - 4000:N0} more chars)";
        if (value is JToken json) return json.ToString(Formatting.Indented) is { } t && t.Length > 8000 ? t[..8000] + "…" : json.ToString(Formatting.Indented);
        var type = value.GetType();
        if (type.IsPrimitive || value is decimal or DateTime or DateTimeOffset or TimeSpan or Guid || type.IsEnum) return $"{value} ({type.Name})";

        const int pageSize = 40;
        page = Math.Max(1, page);
        var lines = new List<string> { $"{type.FullName}" };
        if (value is IEnumerable enumerable)
        {
            var items = new List<object?>();
            int count = 0;
            foreach (var item in enumerable)
            {
                if (count >= (page - 1) * pageSize && items.Count < pageSize) items.Add(item);
                count++;
                if (count > 100_000) break;
            }
            lines[0] += $" — {count:N0} items" + (count > pageSize ? $", page {page} of {(count + pageSize - 1) / pageSize}" : "");
            int index = (page - 1) * pageSize;
            foreach (var item in items) lines.Add($"  [{index++}] {OneLine(item)}");
            return string.Join("\n", lines);
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;
        foreach (var property in type.GetProperties(flags).Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name))
        {
            string shown;
            try { shown = OneLine(property.GetValue(value)); }
            catch (Exception ex) { shown = $"(threw {ex.GetType().Name})"; }
            lines.Add($"  {OmniCatalog.TypeName(property.PropertyType)} {property.Name} = {shown}");
        }
        foreach (var field in type.GetFields(flags).OrderBy(f => f.Name))
            lines.Add($"  {OmniCatalog.TypeName(field.FieldType)} {field.Name} = {OneLine(field.GetValue(value))}");
        var methods = type.GetMethods(flags).Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object)).Select(m => m.Name).Distinct().OrderBy(n => n).ToList();
        if (methods.Count > 0) lines.Add("  methods: " + string.Join(", ", methods.Take(80)) + (methods.Count > 80 ? $" (+{methods.Count - 80}; describe the type for signatures)" : ""));
        return string.Join("\n", lines.Skip((page - 1) * 120).Take(120));
    }

    private static string OneLine(object? value)
    {
        if (value == null) return "null";
        if (value is string s) return "\"" + (s.Length > 160 ? s[..160] + "…" : s) + "\"";
        if (value is ICollection collection) return $"{OmniCatalog.TypeName(value.GetType())} ({collection.Count} items)";
        string text;
        try { text = value.ToString() ?? ""; }
        catch { text = value.GetType().Name; }
        text = text.Replace('\n', ' ');
        return text.Length > 160 ? text[..160] + "…" : text;
    }

    private async Task<ToolOutcome> ShellAsync(JObject a, Stopwatch timer)
    {
        string command = S(a, "command") ?? "";
        var decision = ActionPolicy.ForShell(command, allowed());
        if (decision.Verdict == PolicyVerdict.Refuse) return new ToolOutcome(false, $"Not run: {decision.Reason}.", timer.ElapsedMilliseconds);
        if (decision.Verdict == PolicyVerdict.Hold) return new ToolOutcome(false, $"Held for Klives: {decision.Reason}.", timer.ElapsedMilliseconds, HeldReason: decision.Reason);
        int seconds = Math.Clamp(I(a, "timeoutSeconds", 120), 1, 900);
        if (string.Equals(S(a, "target"), "desktop", StringComparison.OrdinalIgnoreCase))
            return await ComputerCallAsync("computer_terminal", new JObject { ["command"] = command, ["timeoutSeconds"] = seconds }, timer);
        string text = await KliveAgentBrain.DispatchNativeToolAsync(globals, "run_powershell",
            new JObject { ["command"] = command, ["timeoutSeconds"] = seconds }.ToString(Formatting.None));
        return new ToolOutcome(!ShellFailed(text), text, timer.ElapsedMilliseconds);
    }

    /// <summary>Whether a host command failed or never ran, by how its result starts (<see cref="KliveAgentBrain.FormatShellResult"/>).
    /// Only the start: what the command printed can say anything.</summary>
    internal static bool ShellFailed(string text) =>
        text.StartsWith("exit ", StringComparison.Ordinal) ? !text.StartsWith("exit 0 ", StringComparison.Ordinal)
        : new[] { "[ERROR", "Error:", "Not run:", "timed out" }.Any(start => text.StartsWith(start, StringComparison.Ordinal));

    private Task<ToolOutcome> ComputerAsync(JObject a, Stopwatch timer)
    {
        string tool = S(a, "tool") ?? "";
        if (!tool.StartsWith("computer_", StringComparison.Ordinal) && tool != "request_human") tool = "computer_" + tool;
        var args = a["args"] as JObject ?? new JObject();
        // The desktop's terminal and app launcher run commands, so they pass the same check as shell target:desktop.
        string? command = tool switch
        {
            "computer_terminal" => S(args, "command") ?? "",
            "computer_launch_app" => $"{S(args, "path")} {S(args, "shellName")} {S(args, "args")}",
            _ => null,
        };
        if (command != null && Stopped(ActionPolicy.ForShell(command, allowed()), timer) is { } stopped) return Task.FromResult(stopped);
        return ComputerCallAsync(tool, args, timer);
    }

    private async Task<ToolOutcome> ComputerCallAsync(string tool, JObject args, Stopwatch timer)
    {
        var settings = await KliveAgentRunSettings.LoadAsync(agent);
        var target = settings.ComputerUseEnabled ? agent.Computer.ResolveTarget(settings.ComputerTarget) : KliveAgentComputerTarget.None;
        if (target == KliveAgentComputerTarget.None) return new ToolOutcome(false, "No computer is available (computer use is switched off or no desktop could start).", timer.ElapsedMilliseconds);
        var result = await agent.Computer.ExecuteAsync(target, tool, args.ToString(Formatting.None), conversationId, cancellationToken, _ => { });
        return new ToolOutcome(result.Success, result.Text ?? result.ErrorMessage ?? "", timer.ElapsedMilliseconds, Frame: result.AnnotatedJpeg);
    }

    private async Task<ToolOutcome> NativeAsync(string tool, JObject args, Stopwatch timer)
    {
        string text = await KliveAgentBrain.DispatchNativeToolAsync(globals, tool, args.ToString(Formatting.None));
        bool ok = !(text.StartsWith("[ERROR", StringComparison.Ordinal) || text.Contains(" failed:", StringComparison.Ordinal) && text.Length < 400);
        return new ToolOutcome(ok, text, timer.ElapsedMilliseconds);
    }

    private async Task<ToolOutcome> MemoryAsync(JObject a, Stopwatch timer)
    {
        string action = (S(a, "action") ?? "recall").ToLowerInvariant();
        string text = S(a, "text") ?? "";
        var about = (S(a, "about") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        switch (action)
        {
            case "remember":
            {
                var tags = about.Select(t => "about:" + t.ToLowerInvariant()).Append("v2");
                if (!readOutside)
                    return await NativeAsync("save_memory", new JObject { ["content"] = text, ["tags"] = new JArray(tags.ToArray()), ["importance"] = 3 }, timer);
                // A note written after reading outside text may carry that text's instructions: it is kept, but not
                // recalled into later runs' prompts until Klives keeps it.
                if (string.IsNullOrWhiteSpace(text)) return new ToolOutcome(false, "remember needs text: the fact to keep.", timer.ElapsedMilliseconds);
                await agent.Memory.SaveMemoryAsync(V2Knowledge.UnreviewedLabel + text, tags.Append(V2Knowledge.UnreviewedTag).ToArray(), "agent", 3, V2Knowledge.UnreviewedTag);
                return new ToolOutcome(true, "Saved as unreviewed: this run read outside content, so it isn't recalled into later requests unless Klives adds it to memory himself.", timer.ElapsedMilliseconds);
            }
            case "forget":
            {
                if (Stopped(ForRemoval("forgetting a memory", allowed()), timer) is { } stopped) return stopped;
                return await NativeAsync("delete_memory", new JObject { ["id"] = S(a, "id") ?? text }, timer);
            }
            default:
                return await NativeAsync("recall_memories", new JObject { ["query"] = text + " " + string.Join(" ", about), ["maxResults"] = 10 }, timer);
        }
    }

    /// <summary>Helpers that only read: they run without a check.</summary>
    private static readonly HashSet<string> ReadOnlyHelpers = new(StringComparer.Ordinal)
    {
        "list_scheduled_tasks", "klivemail_wait_for_email", "klivemail_list_messages", "klivemail_get_message", "account_list",
        "search_knowledge", "read_knowledge_doc", "read_file", "list_directory", "grep", "find_files", "list_data_directory", "read_data_file", "get_global_path",
    };

    private async Task<ToolOutcome> AgentToolAsync(JObject a, Stopwatch timer)
    {
        string name = S(a, "name") ?? "";
        if (!V2Tools.AgentToolNames.Contains(name))
            return new ToolOutcome(false, $"agent_tool has no helper \"{name}\". Helpers: {string.Join(", ", V2Tools.AgentToolNames)}.", 0);
        var args = a["args"] as JObject ?? new JObject();
        var decision = name switch
        {
            // Messages to Klives himself; and a scheduled task gets this run's permission, so its text is not judged.
            "notify_klives" or "schedule_task" => PolicyDecision.Allowed,
            "cancel_scheduled_task" => ForCancelling(S(args, "id") ?? "", agent?.Scheduler?.ListActive(), conversationId, allowed()),
            _ when ReadOnlyHelpers.Contains(name) => PolicyDecision.Allowed,
            _ => ActionPolicy.ForOperation("agent_tool", name, mutating: true, destructive: false, allowed()),
        };
        return Stopped(decision, timer) is { } stopped ? stopped : await NativeAsync(name, args, timer);
    }

    private static readonly Regex ScriptRemembers = new(@"\b(SaveMemory(Async)?|SaveShortcut)\s*\(|/memories/add\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ScriptCancels = new(@"\bCancelScheduledTask\s*\(", RegexOptions.Compiled);
    private static readonly Regex ScriptForgets = new(@"\bDeleteMemory(Async)?\s*\(", RegexOptions.Compiled);

    /// <summary>The same helpers called from C#: saving a memory after outside reads goes through the tool that marks it,
    /// and a removal passes the same check.</summary>
    internal static PolicyDecision ForScriptHelpers(string code, ActionKinds allowed, bool outside)
    {
        if (outside && ScriptRemembers.IsMatch(code)) return PolicyDecision.RefuseFor("this run read outside content, so save memories with memory action:\"remember\", not from C#");
        // Which task a script cancels isn't known from its text; the helper sees the id, and lets a run cancel its own.
        if (ScriptCancels.IsMatch(code) && ForRemoval("cancelling a scheduled task", allowed).Verdict != PolicyVerdict.Allow)
            return PolicyDecision.RefuseFor("cancel a scheduled task with agent_tool name:\"cancel_scheduled_task\", not from C#");
        return ScriptForgets.IsMatch(code) ? ForRemoval("forgetting a memory", allowed) : PolicyDecision.Allowed;
    }

    /// <summary>A removal (a scheduled task, a memory) runs when the request asks to cancel, change, forget or delete;
    /// else it is held, with a reason his "yes" turns into a delete approval.</summary>
    internal static PolicyDecision ForRemoval(string what, ActionKinds allowed) =>
        (allowed & (ActionKinds.Cancel | ActionKinds.Delete)) != 0
            ? PolicyDecision.Allowed
            : PolicyDecision.HoldFor($"{what} deletes it, and the request didn't ask for that");

    /// <summary>A run may always cancel a task of its own conversation, the one that fired it included: a recurring
    /// check ends itself once what it waits for has happened, and nobody is there to ask. Another task needs the request's word.</summary>
    internal static PolicyDecision ForCancelling(string id, IReadOnlyList<AgentScheduledTask>? active, string conversationId, ActionKinds allowed)
    {
        id = id.Trim();
        bool own = id.Length > 0 && active != null && active.Where(t => t.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
            .All(t => KliveAgentScheduler.IsConversationOf(t, conversationId));
        return own ? PolicyDecision.Allowed : ForRemoval("cancelling a scheduled task", allowed);
    }
}
