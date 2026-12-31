using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Omnipotent.Profiles.Permissions;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>What calling a route does, for the policy (Klives's rule: ask only before deleting data,
/// spending money, or messaging someone he didn't name).</summary>
internal enum ActionSafety { Read, Write, Destructive, Messaging, Money }

internal sealed record RouteParameter(string Name, string Where, string? Type);

/// <summary>One HTTP route as KliveAgent sees it: what it is (from the permission that gates it), what it
/// takes (read from its handler's source), and what calling it does.</summary>
internal sealed record RouteEntry(
    string Path,
    string Method,
    string Kind,
    string PermissionKey,
    string Service,
    string Area,
    string Title,
    string Description,
    PermissionTier Tier,
    bool Sensitive,
    ActionSafety Safety,
    IReadOnlyList<RouteParameter> Parameters,
    bool ParametersRead,
    string? BodyType,
    string? SourceFile,
    int? SourceLine,
    string? HandlerSource,
    string? Excluded)
{
    public string Id => Method + " " + Path;
    public bool Callable => Excluded == null && Kind != "websocket";
}

/// <summary>
/// Every route Omnipotent serves, as a catalog KliveAgent searches and calls. Built from KliveAPI's own
/// table (path, method, kind and the gating permission's service/area/title/description, which every route
/// has) and, where the handler's source is on disk, the parameters it reads.
///
/// v1 had <c>omni_api</c> but no list of routes or parameters, so it guessed paths ("three 404s in a row for
/// /omnitrader/…") and fell back to raw SQL against tables the routes already query properly.
/// </summary>
internal static class RouteCatalog
{
    internal const string DeployRefusal = "it starts the server update, which stops every service and rebuilds from source; that is Klives's to start";

    /// <summary>Routes KliveAgent never calls: ones that start KliveAgent runs (a run calling itself), and the
    /// one that rebuilds and restarts the server under it.</summary>
    internal static string? ExclusionFor(string method, string path)
    {
        string p = path.ToLowerInvariant();
        if (method != "GET" && (p is "/kliveagent/chat" or "/kliveagent/chat/steer" or "/kliveagent/jobs/create"
                                  or "/kliveagent/jobs/steer" or "/kliveagent/jobs/resume" or "/kliveagent/capabilities/execute"))
            return "starts or steers a KliveAgent run (a run cannot call itself)";
        if (method != "GET" && (p.StartsWith("/kliveagent/evals", StringComparison.Ordinal) || p == "/kliveagent/conversations/engine"))
            return "changes how KliveAgent itself is run or judged";
        if (p.TrimEnd('/') == "/generalbotstatistics/updatebot") return DeployRefusal;
        if (CS2ArbitrageBot.Steam.SteamIdentityVault.RefusalFor(p) is { } refusal) return refusal;
        return null;
    }

    internal static readonly string[] DestructiveWords = { "delete", "remove", "purge", "wipe", "destroy", "drop", "erase", "reset", "clear", "uninstall", "revoke" };
    internal static readonly string[] MessagingWords = { "send", "message", "messages", "dm", "reply", "post", "notify", "broadcast", "email", "mail", "announce", "ping", "tweet", "publish" };
    internal static readonly string[] MoneyWords = { "buy", "sell", "order", "orders", "trade", "trades", "deposit", "withdraw", "transfer", "pay", "payment", "purchase", "checkout", "fund", "listing", "list-item", "relist" };

    internal static IEnumerable<string> Words(string text)
    {
        string spaced = Regex.Replace(text ?? string.Empty, "([a-z0-9])([A-Z])", "$1 $2");
        return Regex.Split(spaced.ToLowerInvariant(), "[^a-z0-9]+").Where(w => w.Length > 0);
    }

    // What is done to messages already there; "messages" in such a path is what it works on, not a message sent.
    private static readonly HashSet<string> SendsNothing = new(StringComparer.Ordinal) { "mark-read", "mark-unread", "bulk-read", "translate", "search" };

    private static bool OnlyReadsMessages(string path)
    {
        string p = path.TrimEnd('/').Replace('_', '-').ToLowerInvariant();
        return p == "/translate/messages" || SendsNothing.Contains(p[(p.LastIndexOf('/') + 1)..]);
    }

    internal static ActionSafety Classify(string method, string path, PermissionTier tier, string permissionKey)
    {
        var words = Words(path).ToHashSet(StringComparer.Ordinal);
        bool reads = method is "GET" or "HEAD";
        if (method == "DELETE" || (!reads && DestructiveWords.Any(words.Contains))) return ActionSafety.Destructive;
        if (!reads && MoneyWords.Any(words.Contains) && (tier == PermissionTier.Critical || permissionKey.StartsWith("omnitrader", StringComparison.OrdinalIgnoreCase)
                                                         || permissionKey.StartsWith("cs2", StringComparison.OrdinalIgnoreCase)))
            return ActionSafety.Money;
        // OmniTrader's and CS2's critical permissions guard live money whatever the path says: arming a deployment,
        // promoting a strategy, closing positions to cut risk, connecting a venue. A preview changes nothing.
        if (!reads && tier == PermissionTier.Critical && !words.Contains("preview")
            && (permissionKey.StartsWith("omnitrader", StringComparison.OrdinalIgnoreCase) || permissionKey.StartsWith("cs2", StringComparison.OrdinalIgnoreCase)))
            return ActionSafety.Money;
        if (OnlyReadsMessages(path)) words.ExceptWith(new[] { "message", "messages" });
        if (!reads && MessagingWords.Any(words.Contains)) return ActionSafety.Messaging;
        if (reads)
        {
            // An action behind GET (kapi.py refuses these too): /timemanager/prefiretask, /memescraper/deleteInstagramSource.
            if (DestructiveWords.Any(words.Contains) || words.Any(w => w.StartsWith("delete") || w.StartsWith("remove"))) return ActionSafety.Destructive;
            if (words.Any(w => w.StartsWith("prefire") || w == "fire" || w == "trigger")) return ActionSafety.Write;
            return ActionSafety.Read;
        }
        return ActionSafety.Write;
    }

    /// <summary>The catalog from KliveAPI's route table, with parameters from the source tree at <paramref name="sourceRoot"/>.</summary>
    internal static IReadOnlyList<RouteEntry> Build(IEnumerable<Services.KliveAPI.KliveAPI.RouteDescriptor> routes, RouteSourceIndex? source)
    {
        var list = new List<RouteEntry>();
        foreach (var route in routes)
        {
            var permission = route.Permission;
            var handler = source?.FindHandler(route.Path, route.Method);
            var (parameters, bodyType) = handler == null ? (new List<RouteParameter>(), (string?)null) : ReadParameters(handler.Source);
            list.Add(new RouteEntry(
                route.Path, route.Method, route.Kind,
                permission?.Key ?? "", permission?.Service ?? "", permission?.Area ?? "", permission?.Title ?? "", permission?.Description ?? "",
                permission?.Tier ?? PermissionTier.Read, permission?.Sensitive ?? false,
                Classify(route.Method, route.Path, permission?.Tier ?? PermissionTier.Read, permission?.Key ?? ""),
                parameters, handler != null, bodyType, handler?.File, handler?.Line,
                handler?.Source, route.Kind == "websocket" ? "a WebSocket (not callable as a request)" : ExclusionFor(route.Method, route.Path)));
        }
        return list;
    }

    private static readonly Regex QueryGet = new(@"userParameters(?:\.Get\(\s*|\[\s*)""(?<n>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex QueryHelper = new(@"\b(?:ParseInt|ParseLong|ParseDouble|ParseBool|ParseDate|Query|QueryInt|QueryLong|QueryBool|QueryString|Param|IntParam|BoolParam|GetParam)\s*\(\s*req\s*,\s*""(?<n>[^""]+)""", RegexOptions.Compiled);
    private static readonly Regex BodyTyped = new(@"(?:DeserializeObject|Body|Read|ReadJson|ReadBody|ParseBody)\s*<\s*(?<t>[\w.]+)\s*>\s*\(", RegexOptions.Compiled);
    private static readonly Regex BodyField = new(@"\b(?:body|json|payload|obj|data|request|args)\s*\[\s*""(?<n>[^""]+)""\s*\]|\.Value<[\w?]+>\(\s*""(?<n>[^""]+)""\s*\)", RegexOptions.Compiled);

    /// <summary>The query parameters and body a handler reads, from its source text.</summary>
    internal static (List<RouteParameter> Parameters, string? BodyType) ReadParameters(string handlerSource)
    {
        var parameters = new List<RouteParameter>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string name, string where, string? type)
        {
            if (name.Length > 0 && seen.Add(where + ":" + name)) parameters.Add(new RouteParameter(name, where, type));
        }
        foreach (Match m in QueryGet.Matches(handlerSource)) Add(m.Groups["n"].Value, "query", null);
        foreach (Match m in QueryHelper.Matches(handlerSource)) Add(m.Groups["n"].Value, "query", null);

        string? bodyType = null;
        foreach (Match m in BodyTyped.Matches(handlerSource))
        {
            string typeName = m.Groups["t"].Value;
            if (typeName is "string" or "object" or "JObject" or "dynamic") continue;
            bodyType ??= typeName;
            foreach (var (name, type) in BodyTypeProperties(typeName)) Add(name, "body", type);
        }
        foreach (Match m in BodyField.Matches(handlerSource)) Add(m.Groups["n"].Value, "body", null);
        return (parameters, bodyType);
    }

    private static readonly Lazy<ILookup<string, Type>> OmnipotentTypes = new(() =>
    {
        Type[] types;
        try { types = typeof(KliveAgent).Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException partial) { types = partial.Types.Where(t => t != null).ToArray()!; }
        return types.ToLookup(t => t.Name, StringComparer.Ordinal);
    });

    /// <summary>A body type's fields as JSON names (a JsonProperty name where there is one).</summary>
    internal static IEnumerable<(string Name, string Type)> BodyTypeProperties(string typeName)
    {
        string shortName = typeName.Split('.').Last();
        var type = OmnipotentTypes.Value[shortName].FirstOrDefault();
        if (type == null) yield break;
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetCustomAttribute<JsonIgnoreAttribute>() != null) continue;
            string name = property.GetCustomAttribute<JsonPropertyAttribute>()?.PropertyName ?? property.Name;
            yield return (name, FriendlyType(property.PropertyType));
        }
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (field.GetCustomAttribute<JsonIgnoreAttribute>() != null) continue;
            string name = field.GetCustomAttribute<JsonPropertyAttribute>()?.PropertyName ?? field.Name;
            yield return (name, FriendlyType(field.FieldType));
        }
    }

    internal static string FriendlyType(Type type)
    {
        var inner = Nullable.GetUnderlyingType(type);
        if (inner != null) return FriendlyType(inner) + "?";
        if (type == typeof(string)) return "string";
        if (type == typeof(bool)) return "bool";
        if (type == typeof(int) || type == typeof(long) || type == typeof(short)) return "integer";
        if (type == typeof(double) || type == typeof(float) || type == typeof(decimal)) return "number";
        if (type.IsEnum) return "one of " + string.Join("|", Enum.GetNames(type).Take(12));
        if (type != typeof(string) && typeof(System.Collections.IEnumerable).IsAssignableFrom(type)) return "list";
        return type.Name;
    }
}

/// <summary>
/// Route paths as they appear in the source, and the handler body after each: the parameters a route reads
/// are found there. Paths built at run time ("/omniscience/v3" + "/people") match on their longest literal
/// ending, so most routes resolve; a route that doesn't is listed with its parameters unknown.
/// </summary>
internal sealed class RouteSourceIndex
{
    internal sealed record Handler(string File, int Line, string Source);

    private readonly List<(string File, string Text, List<(string Literal, int Offset)> Literals)> files = new();
    private static readonly Regex PathLiteral = new(@"""(?<p>/[A-Za-z0-9_\-./{}]*[A-Za-z][A-Za-z0-9_\-./{}]*)""", RegexOptions.Compiled);

    internal int FileCount => files.Count;

    internal static RouteSourceIndex Build(string root, CancellationToken cancellationToken = default)
    {
        var index = new RouteSourceIndex();
        foreach (string file in KliveAgentCodebaseIndex.EnumerateSourceFiles(root, cancellationToken))
        {
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) continue;
            string text;
            try { text = File.ReadAllText(file); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }
            index.AddFile(Path.GetRelativePath(root, file).Replace('\\', '/'), text);
        }
        return index;
    }

    internal void AddFile(string relativePath, string text)
    {
        var literals = new List<(string, int)>();
        foreach (Match m in PathLiteral.Matches(text)) literals.Add((m.Groups["p"].Value, m.Index));
        if (literals.Count > 0) files.Add((relativePath, text, literals));
    }

    /// <summary>The handler registered for <paramref name="path"/>: the literal that is the path, or failing that
    /// its longest ending of at least two segments, followed within a few lines by a lambda. A registration that
    /// names another HTTP method is a different route on the same path and is left out.</summary>
    internal Handler? FindHandler(string path, string method)
    {
        string wanted = path.TrimEnd('/');
        (string File, string Text, int Offset, int Length, string Body)? best = null;
        bool bestNamesMethod = false;
        foreach (var (file, text, literals) in files)
        {
            foreach (var (literal, offset) in literals)
            {
                string lit = literal.TrimEnd('/');
                if (lit.Length < 2) continue;
                bool exact = string.Equals(lit, wanted, StringComparison.OrdinalIgnoreCase);
                bool ending = !exact && lit.Count(c => c == '/') >= 1 && lit.Length >= 5
                              && wanted.EndsWith(lit, StringComparison.OrdinalIgnoreCase)
                              && (wanted.Length == lit.Length || wanted[wanted.Length - lit.Length - 1] != '-');
                if (!exact && !ending) continue;
                int score = exact ? 10_000 + lit.Length : lit.Length;
                if (best != null && (score < best.Value.Length || (score == best.Value.Length && bestNamesMethod))) continue;
                if (!LooksLikeRegistration(text, offset)) continue;
                string handler = HandlerBody(text, offset);
                string? registered = RegisteredMethod(text, offset, handler);
                bool namesMethod = string.Equals(registered, method, StringComparison.OrdinalIgnoreCase);
                if (registered != null && !namesMethod) continue;
                if (best != null && score == best.Value.Length && !namesMethod) continue;
                best = (file, text, offset, score, handler);
                bestNamesMethod = namesMethod;
            }
        }
        if (best == null) return null;
        var (bestFile, bestText, bestOffset, _, body) = best.Value;
        int line = 1 + bestText.Take(bestOffset).Count(c => c == '\n');
        return new Handler(bestFile, line, body);
    }

    /// <summary>A literal followed by a lambda in the same call (a route registration), not a URL in a string.</summary>
    private static bool LooksLikeRegistration(string text, int offset)
    {
        int end = Math.Min(text.Length, offset + 400);
        string after = text[offset..end];
        return after.Contains("=>", StringComparison.Ordinal);
    }

    private static readonly Regex MethodWrapper = new(@"\b(?:Map)?(?<m>Get|Post|Put|Delete|Patch)(?:Async|Route)?\s*\(\s*\$?$", RegexOptions.Compiled);
    private static readonly Regex MethodArgument = new(@"\bHttpMethods?\.(?<m>Get|Post|Put|Delete|Patch)\b", RegexOptions.Compiled);

    /// <summary>The HTTP method a registration names: its wrapper (<c>Post("/x", …</c>), or the HttpMethod argument
    /// before or after the handler. Null when the source doesn't say.</summary>
    private static string? RegisteredMethod(string text, int offset, string handler)
    {
        int from = Math.Max(0, offset - 40);
        if (MethodWrapper.Match(text[from..offset]) is { Success: true } wrapper) return wrapper.Groups["m"].Value;
        int arrow = text.IndexOf("=>", offset, StringComparison.Ordinal);
        if (arrow > offset && MethodArgument.Match(text[offset..arrow]) is { Success: true } before) return before.Groups["m"].Value;
        // An expression handler runs to the end of the call, so the arguments after it are part of its text.
        if (!handler.EndsWith('}') && handler.Length < 20_000 && MethodArgument.Matches(handler) is { Count: > 0 } inside) return inside[^1].Groups["m"].Value;
        int end = offset + handler.Length;
        int stop = end >= text.Length ? -1 : text.IndexOf(';', end);
        if (stop < 0) stop = text.Length;
        return stop > end && stop - end <= 400 && MethodArgument.Match(text[end..stop]) is { Success: true } after ? after.Groups["m"].Value : null;
    }

    /// <summary>The lambda after the literal: its brace block, or the expression up to the call's end.</summary>
    internal static string HandlerBody(string text, int offset)
    {
        int arrow = text.IndexOf("=>", offset, StringComparison.Ordinal);
        if (arrow < 0) return string.Empty;
        int i = arrow + 2;
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        int limit = Math.Min(text.Length, i + 20_000);
        if (i < text.Length && text[i] == '{')
        {
            int depth = 0;
            for (int j = i; j < limit; j++)
            {
                char c = text[j];
                if (c == '{') depth++;
                else if (c == '}' && --depth == 0) return text[offset..(j + 1)];
            }
            return text[offset..limit];
        }
        int parens = 0;
        for (int j = i; j < limit; j++)
        {
            char c = text[j];
            if (c == '(') parens++;
            else if (c == ')' && --parens < 0) return text[offset..j];
            else if (c == ';' && parens == 0) return text[offset..j];
        }
        return text[offset..limit];
    }
}
