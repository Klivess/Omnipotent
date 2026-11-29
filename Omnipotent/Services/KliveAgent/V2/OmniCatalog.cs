using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;

namespace Omnipotent.Services.KliveAgent.V2;

internal sealed record CatalogHit(string Kind, string Id, string Title, string Summary, double Score);

/// <summary>A live service: its name as Klives says it, the type a script names, and the words that find it.</summary>
internal sealed record ServiceEntry(string Name, Type Type, IReadOnlyList<string> Aliases);

/// <summary>
/// Everything KliveAgent can act through, searchable by what it does: every route, every running service and
/// its members, and the public types of the loaded assemblies (DSharpPlus included, extension methods too).
/// <c>find</c> answers from memory in milliseconds; <c>describe</c> gives one item in full, paged.
///
/// On 29 Nov 2026 KliveAgent looked for a voice-join method with GetObjectMembers on the bot service, got a
/// list cut off at 40 items, and never saw DSharpPlus.VoiceNext's <c>ConnectAsync</c> extension method,
/// because member listings cannot show extension methods. Here "join voice channel" finds it directly.
/// </summary>
internal sealed class OmniCatalog
{
    private readonly List<(CatalogHit Hit, HashSet<string> Words)> entries = new();
    private readonly Dictionary<string, RouteEntry> routesById = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ServiceEntry> servicesByName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Type> typesByName = new(StringComparer.Ordinal);
    private readonly ILookup<Type, MethodInfo> extensionsByTarget;
    private readonly Dictionary<string, ServiceTools.OmniOperation> operationsById = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<RouteEntry> Routes => routesById.Values;
    public IReadOnlyCollection<ServiceEntry> Services => servicesByName.Values;

    /// <summary>Words that mean the same to the person asking as to the API: "join" a voice channel is "connect".</summary>
    private static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.Ordinal)
    {
        ["join"] = new[] { "connect" }, ["leave"] = new[] { "disconnect" }, ["send"] = new[] { "post", "message" },
        ["message"] = new[] { "send", "dm" }, ["dm"] = new[] { "message", "direct" }, ["delete"] = new[] { "remove" },
        ["remove"] = new[] { "delete" }, ["list"] = new[] { "get", "all" }, ["find"] = new[] { "search", "get" },
        ["search"] = new[] { "find", "query" }, ["start"] = new[] { "run", "begin" }, ["stop"] = new[] { "cancel", "halt" },
        ["status"] = new[] { "overview", "health", "summary" }, ["discord"] = new[] { "klivebot", "dsharpplus", "guild", "channel" },
        ["voice"] = new[] { "voicenext", "vc" }, ["bot"] = new[] { "klivebot" }, ["deployed"] = new[] { "deployment", "deployments" },
        ["strategies"] = new[] { "strategy", "studio" }, ["cv"] = new[] { "resume", "klivecloud", "file" },
        ["file"] = new[] { "klivecloud", "item" }, ["email"] = new[] { "mail", "klivemail" }, ["reply"] = new[] { "respond", "message" },
        ["react"] = new[] { "reaction", "emoji" }, ["schedule"] = new[] { "scheduled", "timemanager", "task" },
        ["workout"] = new[] { "workouts", "hevy" }, ["uptime"] = new[] { "uptimestatistics", "running" },
    };

    public OmniCatalog(IEnumerable<RouteEntry> routes, IEnumerable<ServiceEntry> services, IEnumerable<Assembly> assemblies,
        IEnumerable<ServiceTools.OmniOperation>? operations = null)
    {
        // Typed operations (the omniservice registry): what v1 offered as omnitrader_research op=… and the like.
        foreach (var operation in operations ?? Array.Empty<ServiceTools.OmniOperation>())
        {
            string opId = $"{operation.ToolName}.{operation.Op}";
            operationsById[opId] = operation;
            string description = operation.Description ?? "";
            int stop = description.IndexOf(". ", StringComparison.Ordinal);
            string first = stop > 0 && stop < 200 ? description[..(stop + 1)] : description.Length > 200 ? description[..200] + "…" : description;
            Add(new CatalogHit("op", "op:" + opId, $"{operation.ToolName} op={operation.Op}",
                    first + (operation.Destructive ? " · irreversible" : operation.Mutating ? " · changes state" : ""), 0),
                operation.ToolName, operation.Op, operation.ServiceDisplayName, operation.Group ?? "", description);
        }

        foreach (var route in routes)
        {
            routesById[route.Id] = route;
            string title = $"{route.Method} {route.Path}";
            string summary = Join(" › ", route.Service, route.Area, route.Title)
                             + (route.Parameters.Count > 0 ? " · takes " + string.Join(", ", route.Parameters.Select(p => p.Name).Take(8)) : "")
                             + (route.Safety != ActionSafety.Read ? $" · {route.Safety.ToString().ToLowerInvariant()}" : "")
                             + (route.Excluded != null ? " · not callable: " + route.Excluded : "");
            Add(new CatalogHit("route", "route:" + route.Id, title, summary, 0),
                route.Path, route.Service, route.Area, route.Title, route.Description, route.PermissionKey,
                string.Join(" ", route.Parameters.Select(p => p.Name)), route.Method == "GET" ? "get read list show" : "do change set update");
        }

        foreach (var service in services)
        {
            servicesByName[service.Name] = service;
            foreach (string alias in service.Aliases) servicesByName.TryAdd(alias, service);
            Add(new CatalogHit("service", "service:" + service.Name, service.Name, $"running service ({service.Type.Name}); describe it for its members", 0),
                service.Name, service.Type.Name, string.Join(" ", service.Aliases));
            foreach (var member in PublicMembers(service.Type).Take(400))
                Add(new CatalogHit("member", $"member:{service.Type.Name}.{member.Name}", $"{service.Name}.{member.Name}", DescribeMember(member), 0),
                    member.Name, service.Name, service.Type.Name);
        }

        var extensions = new List<MethodInfo>();
        foreach (var assembly in assemblies)
        {
            if (assembly.IsDynamic) continue;
            string assemblyName = assembly.GetName().Name ?? "";
            if (IsFrameworkAssembly(assemblyName)) continue;
            Type[] types;
            try { types = assembly.GetExportedTypes(); }
            catch { continue; }
            foreach (var type in types)
            {
                if (type.IsNested && !type.IsNestedPublic) continue;
                typesByName.TryAdd(type.FullName ?? type.Name, type);
                typesByName.TryAdd(type.Name, type);
                if (type.IsSealed && type.IsAbstract && type.IsDefined(typeof(ExtensionAttribute), false))
                {
                    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static))
                    {
                        if (!method.IsDefined(typeof(ExtensionAttribute), false)) continue;
                        extensions.Add(method);
                        var target = method.GetParameters().FirstOrDefault()?.ParameterType;
                        Add(new CatalogHit("extension", $"member:{type.Name}.{method.Name}",
                                $"{target?.Name}.{method.Name} (extension in {type.FullName})", Signature(method), 0),
                            method.Name, type.Name, target?.Name ?? "", assemblyName);
                    }
                }
                Add(new CatalogHit("type", "type:" + (type.FullName ?? type.Name), type.FullName ?? type.Name,
                        $"{(type.IsEnum ? "enum" : type.IsInterface ? "interface" : "class")} in {assemblyName}", 0),
                    type.Name, type.Namespace ?? "", assemblyName);
            }
        }
        extensionsByTarget = extensions.ToLookup(m => m.GetParameters()[0].ParameterType);
    }

    private static bool IsFrameworkAssembly(string name) =>
        name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft", StringComparison.Ordinal)
        || name is "mscorlib" or "netstandard" or "WindowsBase" || name.StartsWith("Anthropic", StringComparison.Ordinal);

    private void Add(CatalogHit hit, params string[] texts)
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        foreach (string text in texts.Append(hit.Title))
            foreach (string word in RouteCatalog.Words(text)) words.Add(word);
        entries.Add((hit, words));
    }

    private static string Join(string separator, params string[] parts) =>
        string.Join(separator, parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <summary>The best matches for <paramref name="query"/>, ranked by words in common (synonyms count for
    /// less, and a word only part-matches as a prefix). <paramref name="kinds"/> narrows to route, service,
    /// member, extension, type.</summary>
    public IReadOnlyList<CatalogHit> Find(string query, string? kinds = null, int max = 15)
    {
        var queryWords = RouteCatalog.Words(query).Where(w => w.Length > 1 && !StopWords.Contains(w)).Distinct().ToList();
        if (queryWords.Count == 0) return Array.Empty<CatalogHit>();
        var allowed = string.IsNullOrWhiteSpace(kinds) ? null
            : kinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var scored = new List<CatalogHit>();
        foreach (var (hit, words) in entries)
        {
            if (allowed != null && !allowed.Contains(hit.Kind)) continue;
            double score = 0;
            int matched = 0;
            foreach (string word in queryWords)
            {
                double best = words.Contains(word) ? 3 : 0;
                if (best == 0 && word.Length >= 4 && words.Any(w => w.StartsWith(word, StringComparison.Ordinal) || word.StartsWith(w, StringComparison.Ordinal) && w.Length >= 4)) best = 1.5;
                if (best == 0 && Synonyms.TryGetValue(word, out var alternatives) && alternatives.Any(words.Contains)) best = 1.2;
                if (best > 0) matched++;
                score += best;
            }
            if (matched == 0) continue;
            score *= (double)matched / queryWords.Count;   // covering every word beats repeating one
            score += hit.Kind switch { "route" => 0.4, "service" => 0.6, "extension" => 0.3, "member" => 0.2, _ => 0 };
            score -= Math.Min(1.0, words.Count / 60.0);
            scored.Add(hit with { Score = Math.Round(score, 2) });
        }
        return scored.OrderByDescending(h => h.Score).ThenBy(h => h.Title.Length).Take(Math.Clamp(max, 1, 50)).ToList();
    }

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    { "the", "a", "an", "to", "of", "in", "on", "for", "and", "or", "me", "my", "it", "is", "with", "how", "what", "do", "can", "you", "your", "i", "please" };

    public RouteEntry? Route(string methodAndPath)
    {
        string id = methodAndPath.Trim();
        if (id.StartsWith("route:", StringComparison.OrdinalIgnoreCase)) id = id[6..];
        return routesById.TryGetValue(id, out var route) ? route : null;
    }

    public RouteEntry? Route(string method, string path) => Route($"{method.Trim().ToUpperInvariant()} {NormalizePath(path)}");

    internal static string NormalizePath(string path)
    {
        string p = (path ?? "").Trim();
        int q = p.IndexOf('?');
        if (q >= 0) p = p[..q];
        if (!p.StartsWith('/')) p = "/" + p;
        return p.Length > 1 ? p.TrimEnd('/') : p;
    }

    /// <summary>Routes whose path is close to <paramref name="path"/>, for a wrong guess.</summary>
    public IReadOnlyList<string> NearRoutes(string path, int max = 6)
    {
        var words = RouteCatalog.Words(path).ToHashSet(StringComparer.Ordinal);
        return routesById.Values
            .Select(r => (r, overlap: RouteCatalog.Words(r.Path).Count(words.Contains)))
            .Where(x => x.overlap > 0)
            .OrderByDescending(x => x.overlap).ThenBy(x => x.r.Path.Length)
            .Take(max).Select(x => x.r.Id).ToList();
    }

    /// <summary>The services a text names, by name, type name or alias ("the discord bot" → KliveBotDiscord), as whole words.</summary>
    public IReadOnlyList<string> ServicesNamedIn(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var found = new List<string>();
        foreach (var (alias, service) in servicesByName.Select(kv => (kv.Key, kv.Value)).Concat(servicesByName.Values.Distinct().Select(s => (s.Type.Name, s))))
        {
            if (alias.Length < 3 || found.Contains(service.Name)) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(text, @"(?<![A-Za-z0-9])" + System.Text.RegularExpressions.Regex.Escape(alias) + @"(?![A-Za-z0-9])",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                found.Add(service.Name);
        }
        return found;
    }

    public ServiceEntry? Service(string name)
    {
        string n = (name ?? "").Trim();
        if (n.StartsWith("service:", StringComparison.OrdinalIgnoreCase)) n = n[8..];
        if (servicesByName.TryGetValue(n, out var service)) return service;
        string squashed = new string(n.Where(char.IsLetterOrDigit).ToArray());
        return servicesByName.Values.FirstOrDefault(s => new string(s.Name.Where(char.IsLetterOrDigit).ToArray()).Equals(squashed, StringComparison.OrdinalIgnoreCase)
                                                        || s.Type.Name.Equals(squashed, StringComparison.OrdinalIgnoreCase));
    }

    public Type? FindType(string name)
    {
        string n = (name ?? "").Trim();
        if (n.StartsWith("type:", StringComparison.OrdinalIgnoreCase)) n = n[5..];
        return typesByName.TryGetValue(n, out var type) ? type : Service(n)?.Type;
    }

    /// <summary>One item in full. Ids are those <see cref="Find"/> returns: route:METHOD /path, service:Name,
    /// type:Full.Name, member:Type.Member.</summary>
    public string Describe(string id, int page = 1)
    {
        id = (id ?? "").Trim();
        if (Route(id) is { } route) return DescribeRoute(route);
        if (id.StartsWith("member:", StringComparison.OrdinalIgnoreCase)) return DescribeMemberId(id[7..]);
        if (Operation(id) is { } operation) return DescribeOperation(operation);
        if (Service(id) is { } service)
        {
            var ops = operationsById.Values.Where(o => o.ServiceType == service.Type).OrderBy(o => o.ToolName).ThenBy(o => o.Op).ToList();
            string heading = $"Service \"{service.Name}\" — in a script: Service<{service.Type.FullName}>()"
                + (ops.Count == 0 ? "" : "\nTyped operations (service_op service:\"<tool>\" op:\"<op>\"; describe op:<tool>.<op> for arguments): "
                    + string.Join(", ", ops.Select(o => $"{o.ToolName}.{o.Op}")));
            return DescribeType(service.Type, page, heading);
        }
        if (FindType(id) is { } type) return DescribeType(type, page, null);
        if (id.Contains(' ') && Route(id) == null)
        {
            var parts = id.Split(' ', 2);
            if (parts.Length == 2 && Route(parts[0], parts[1]) is { } byParts) return DescribeRoute(byParts);
        }
        var near = Find(id, max: 6);
        return $"Nothing is called \"{id}\"." + (near.Count > 0 ? " Closest: " + string.Join("; ", near.Select(h => h.Id)) : "");
    }

    /// <summary>A typed operation by id: op:tool.op, tool.op, or "tool op=op" as a brief writes it.</summary>
    public ServiceTools.OmniOperation? Operation(string id)
    {
        string n = (id ?? "").Trim();
        if (n.StartsWith("op:", StringComparison.OrdinalIgnoreCase)) n = n[3..];
        var written = System.Text.RegularExpressions.Regex.Match(n, @"^(?<tool>[a-z0-9_]+)\s+op\s*=\s*(?<op>[a-z0-9_]+)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (written.Success) n = written.Groups["tool"].Value + "." + written.Groups["op"].Value;
        return operationsById.TryGetValue(n, out var operation) ? operation : null;
    }

    private static string DescribeOperation(ServiceTools.OmniOperation operation)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{operation.ToolName} op={operation.Op}  ({operation.ServiceDisplayName}{(operation.Group != null ? " › " + operation.Group : "")})");
        sb.AppendLine(operation.Description);
        sb.AppendLine(operation.Destructive ? "Irreversible." : operation.Mutating ? "Changes state." : "Reads only.");
        sb.AppendLine("Arguments (JSON schema): " + operation.ParameterSchema.ToString(Newtonsoft.Json.Formatting.None));
        sb.Append($"Call it: service_op service:\"{operation.ToolName}\" op:\"{operation.Op}\" args:{{…}}");
        return sb.ToString();
    }

    private static string DescribeRoute(RouteEntry route)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{route.Method} {route.Path}  ({route.Kind})");
        sb.AppendLine($"What: {Join(" › ", route.Service, route.Area, route.Title)}" + (string.IsNullOrWhiteSpace(route.Description) ? "" : $". {route.Description}"));
        sb.AppendLine($"Permission: {route.PermissionKey} ({route.Tier}{(route.Sensitive ? ", sensitive" : "")}). Calling it: {route.Safety.ToString().ToLowerInvariant()}.");
        if (route.Excluded != null) sb.AppendLine("Not callable: " + route.Excluded + ".");
        if (!route.ParametersRead) sb.AppendLine("Parameters: not read from source (no handler found); try the call and read the error, or see the page that uses it.");
        else if (route.Parameters.Count == 0) sb.AppendLine("Parameters: none.");
        else
        {
            foreach (var group in route.Parameters.GroupBy(p => p.Where))
                sb.AppendLine($"{(group.Key == "query" ? "Query" : "Body (JSON)")}: " + string.Join(", ", group.Select(p => p.Type == null ? p.Name : $"{p.Name} ({p.Type})")));
        }
        if (route.BodyType != null) sb.AppendLine($"Body type: {route.BodyType}");
        if (route.SourceFile != null) sb.AppendLine($"Handler: {route.SourceFile}:{route.SourceLine}");
        sb.AppendLine("Call it: call_route method:\"" + route.Method + "\" path:\"" + route.Path + "\""
                      + (route.Parameters.Any(p => p.Where == "query") ? " query:{" + string.Join(", ", route.Parameters.Where(p => p.Where == "query").Take(4).Select(p => $"\"{p.Name}\": …")) + "}" : "")
                      + (route.Parameters.Any(p => p.Where == "body") ? " body:{" + string.Join(", ", route.Parameters.Where(p => p.Where == "body").Take(6).Select(p => $"\"{p.Name}\": …")) + "}" : ""));
        if (!string.IsNullOrWhiteSpace(route.HandlerSource))
        {
            var lines = route.HandlerSource.Split('\n').Take(60).Select(l => l.TrimEnd('\r'));
            sb.AppendLine("Handler source (first 60 lines):");
            sb.AppendLine(string.Join("\n", lines));
        }
        return sb.ToString().TrimEnd();
    }

    private string DescribeMemberId(string typeAndMember)
    {
        int dot = typeAndMember.LastIndexOf('.');
        if (dot <= 0) return $"\"{typeAndMember}\" is not Type.Member.";
        string typeName = typeAndMember[..dot], memberName = typeAndMember[(dot + 1)..];
        var type = FindType(typeName);
        if (type == null) return $"No type called {typeName}.";
        var members = type.GetMember(memberName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
            .Concat(ExtensionsFor(type).Where(m => m.Name == memberName)).ToList();
        if (members.Count == 0) return $"{type.Name} has no member {memberName}.";
        return $"{type.FullName}.{memberName}:\n" + string.Join("\n", members.Select(m => "  " + DescribeMember(m)));
    }

    private IEnumerable<MethodInfo> ExtensionsFor(Type type)
    {
        for (var t = type; t != null; t = t.BaseType)
            foreach (var method in extensionsByTarget[t]) yield return method;
        foreach (var iface in type.GetInterfaces())
            foreach (var method in extensionsByTarget[iface]) yield return method;
    }

    private string DescribeType(Type type, int page, string? heading)
    {
        var lines = new List<string>();
        if (heading != null) lines.Add(heading);
        lines.Add($"{type.FullName} ({type.Assembly.GetName().Name})" + (type.BaseType != null && type.BaseType != typeof(object) ? $" : {type.BaseType.Name}" : ""));
        if (type.IsEnum) { lines.Add("Values: " + string.Join(", ", Enum.GetNames(type))); return string.Join("\n", lines); }
        foreach (var member in PublicMembers(type)) lines.Add("  " + DescribeMember(member));
        var extensions = ExtensionsFor(type).ToList();
        if (extensions.Count > 0)
        {
            lines.Add("Extension methods (call as obj.Method(...); a script needs using " + string.Join(", ", extensions.Select(e => e.DeclaringType?.Namespace).Distinct()) + "):");
            foreach (var method in extensions) lines.Add("  " + Signature(method) + "   [" + method.DeclaringType?.Name + "]");
        }
        const int pageSize = 80;
        int pages = Math.Max(1, (lines.Count + pageSize - 1) / pageSize);
        page = Math.Clamp(page, 1, pages);
        var slice = lines.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        if (pages > 1) slice.Add($"(page {page} of {pages}: describe id:\"type:{type.FullName}\" page:{page + 1} for more)");
        return string.Join("\n", slice);
    }

    internal static IEnumerable<MemberInfo> PublicMembers(Type type) =>
        type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Concat(type.BaseType != null && type.BaseType.Namespace?.StartsWith("Omnipotent") == true
                ? type.BaseType.GetMembers(BindingFlags.Public | BindingFlags.Instance) : Array.Empty<MemberInfo>())
            .Where(m => m is PropertyInfo or FieldInfo or EventInfo || m is MethodInfo { IsSpecialName: false } method && method.DeclaringType != typeof(object))
            .GroupBy(m => m.Name + "|" + (m is MethodInfo mi ? Signature(mi) : ""))
            .Select(g => g.First())
            .OrderBy(m => m is MethodInfo ? 1 : 0).ThenBy(m => m.Name, StringComparer.Ordinal);

    internal static string DescribeMember(MemberInfo member) => member switch
    {
        PropertyInfo p => $"{TypeName(p.PropertyType)} {p.Name} {{ {(p.CanRead ? "get; " : "")}{(p.CanWrite && p.SetMethod?.IsPublic == true ? "set; " : "")}}}",
        FieldInfo f => $"{TypeName(f.FieldType)} {f.Name} (field)",
        EventInfo e => $"event {TypeName(e.EventHandlerType!)} {e.Name}",
        MethodInfo m => Signature(m),
        _ => member.Name,
    };

    internal static string Signature(MethodInfo method)
    {
        var parameters = method.GetParameters();
        bool extension = method.IsDefined(typeof(ExtensionAttribute), false);
        string args = string.Join(", ", parameters.Select((p, i) =>
            (i == 0 && extension ? "this " : "") + TypeName(p.ParameterType) + " " + p.Name + (p.HasDefaultValue ? " = " + (p.DefaultValue ?? "null") : "")));
        string generic = method.IsGenericMethod ? "<" + string.Join(", ", method.GetGenericArguments().Select(a => a.Name)) + ">" : "";
        return $"{(method.IsStatic && !extension ? "static " : "")}{TypeName(method.ReturnType)} {method.Name}{generic}({args})";
    }

    internal static string TypeName(Type type)
    {
        if (type == typeof(void)) return "void";
        if (Nullable.GetUnderlyingType(type) is { } inner) return TypeName(inner) + "?";
        if (type.IsArray) return TypeName(type.GetElementType()!) + "[]";
        if (!type.IsGenericType) return type.Name switch
        {
            "String" => "string", "Int32" => "int", "Int64" => "long", "Boolean" => "bool", "Double" => "double", "Object" => "object", "UInt64" => "ulong",
            _ => type.Name,
        };
        string name = type.Name;
        int tick = name.IndexOf('`');
        if (tick > 0) name = name[..tick];
        return name + "<" + string.Join(", ", type.GetGenericArguments().Select(TypeName)) + ">";
    }
}
