using System.Reflection;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// What v2 runs share across runs: the catalog of everything it can act through (built in the background,
/// rebuilt when the set of routes changes), the route caller, and the Roslyn script host for runtime C#.
/// </summary>
internal sealed class KliveAgentV2Runtime
{
    private readonly KliveAgent agent;
    private readonly SemaphoreSlim catalogGate = new(1, 1);
    private OmniCatalog? catalog;
    private int catalogRouteCount = -1;
    private RouteSourceIndex? sourceIndex;
    private KliveAgentScriptEngine? scripts;

    public KliveAgentV2Runtime(KliveAgent agent)
    {
        this.agent = agent;
        Routes = new V2RouteCaller(() => agent.GetActiveServices());
    }

    public V2RouteCaller Routes { get; }

    private V2GoalJournal? goals;

    /// <summary>Every v2 run's outcome and cost (GET /kliveagent/stats/goals).</summary>
    public V2GoalJournal Goals => LazyInitializer.EnsureInitialized(ref goals, () => new V2GoalJournal())!;

    /// <summary>Goal-suite runs: conversation → suite id, so their records are told apart from Klives's own goals.</summary>
    internal readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> SuiteByConversation = new(StringComparer.OrdinalIgnoreCase);

    private V2MemoryTagger? tagger;

    /// <summary>The one-off pass that tags memories with what they are about (POST /kliveagent/memories/tag).</summary>
    public V2MemoryTagger Tagger => LazyInitializer.EnsureInitialized(ref tagger, () => new V2MemoryTagger(agent))!;

    private V2Evals? evals;

    /// <summary>The goal suite runner (POST /kliveagent/evals/run).</summary>
    public V2Evals Evals => LazyInitializer.EnsureInitialized(ref evals, () => new V2Evals(agent))!;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> heldByConversation = new(StringComparer.Ordinal);

    private static readonly System.Text.RegularExpressions.Regex Affirmative = new(
        @"^\s*(yes|yep|yeah|ya|y|ok|okay|sure|go|go ahead|do it|approved?|confirm(ed)?|fine|alright|please do)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>A run in this conversation held an action for Klives (the reason is the policy's).</summary>
    public void RecordHeld(string conversationId, string reason) => heldByConversation[conversationId] = reason;

    /// <summary>
    /// When the last run held an action and Klives now says yes, the words the policy reads as that action being
    /// asked for; null otherwise. Taken once: the approval covers the held action, not every later one.
    /// </summary>
    public string? TakeApproval(string conversationId, string message)
    {
        if (!heldByConversation.TryRemove(conversationId, out var reason)) return null;
        if (!Affirmative.IsMatch(message ?? "")) return null;
        if (reason.Contains("delet", StringComparison.OrdinalIgnoreCase)) return "approved by Klives: delete it";
        if (reason.Contains("money", StringComparison.OrdinalIgnoreCase)) return "approved by Klives: pay, buy, trade";
        if (reason.Contains("message", StringComparison.OrdinalIgnoreCase)) return "approved by Klives: send the message";
        return "approved by Klives";
    }

    /// <summary>The Roslyn host (held root, kept sessions, repair, diagnostics), warmed on first use.</summary>
    public KliveAgentScriptEngine Scripts => LazyInitializer.EnsureInitialized(ref scripts, () => new KliveAgentScriptEngine(agent))!;

    private int warmed;

    /// <summary>Builds the catalog and the script host in the background, once: at start-up when v2 is the engine,
    /// else when the first v2 run starts, so its first script overlaps the first model call instead of paying a
    /// cold compile (up to a minute on the busy server).</summary>
    public void WarmInBackground()
    {
        if (Interlocked.Exchange(ref warmed, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await GetCatalogAsync(); } catch { /* the first find builds it */ }
            try { await Scripts.WarmupAsync(); } catch { /* the first script builds the host */ }
        });
    }

    /// <summary>The catalog, built once and rebuilt when a service registers or drops routes.</summary>
    public async Task<OmniCatalog> GetCatalogAsync(CancellationToken cancellationToken = default)
    {
        var api = agent.GetActiveServices().OfType<Services.KliveAPI.KliveAPI>().FirstOrDefault();
        var routes = api?.DescribeRoutes() ?? Array.Empty<Services.KliveAPI.KliveAPI.RouteDescriptor>();
        if (catalog != null && routes.Count == catalogRouteCount) return catalog;
        await catalogGate.WaitAsync(cancellationToken);
        try
        {
            if (catalog != null && routes.Count == catalogRouteCount) return catalog;
            sourceIndex ??= await Task.Run(() => BuildSourceIndex(cancellationToken), cancellationToken);
            var entries = RouteCatalog.Build(routes, sourceIndex);
            var services = agent.GetActiveServices().Select(s => new ServiceEntry(s.GetName(), s.GetType(), Aliases(s))).ToList();
            var built = await Task.Run(() => new OmniCatalog(entries, services, AppDomain.CurrentDomain.GetAssemblies(),
                ServiceTools.OmniToolRegistry.Shared.Operations), cancellationToken);
            catalog = built;
            catalogRouteCount = routes.Count;
            return built;
        }
        finally
        {
            catalogGate.Release();
        }
    }

    private static RouteSourceIndex? BuildSourceIndex(CancellationToken cancellationToken)
    {
        string? root = FindSourceRoot(AppContext.BaseDirectory);
        return root == null ? null : RouteSourceIndex.Build(root, cancellationToken);
    }

    /// <summary>The Omnipotent source folder: up from the running build to the first folder holding Services/
    /// beside an Omnipotent.csproj (the server runs from serverBuild inside the checkout).</summary>
    internal static string? FindSourceRoot(string? start)
    {
        for (var dir = string.IsNullOrWhiteSpace(start) ? null : new DirectoryInfo(start); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, "Omnipotent");
            if (File.Exists(Path.Combine(candidate, "Omnipotent.csproj")) && Directory.Exists(Path.Combine(candidate, "Services"))) return candidate;
            if (File.Exists(Path.Combine(dir.FullName, "Omnipotent.csproj")) && Directory.Exists(Path.Combine(dir.FullName, "Services"))) return dir.FullName;
        }
        return null;
    }

    /// <summary>The names Klives uses for a service: "KliveBot" and "the discord bot" for KliveBot Discord Bot.</summary>
    internal static IReadOnlyList<string> Aliases(Service_Manager.OmniService service)
    {
        var aliases = new List<string> { service.GetType().Name };
        string name = service.GetName();
        string squashed = new string(name.Where(char.IsLetterOrDigit).ToArray());
        if (!squashed.Equals(name, StringComparison.Ordinal)) aliases.Add(squashed);
        string lower = name.ToLowerInvariant();
        if (lower.Contains("discord")) aliases.AddRange(new[] { "KliveBot", "discord", "discord bot", "the bot" });
        if (lower.Contains("omniscience")) aliases.Add("Omniscience");
        if (lower.Contains("workout")) aliases.AddRange(new[] { "workouts", "gym" });
        if (lower.Contains("kliveapi")) aliases.Add("api");
        return aliases.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
