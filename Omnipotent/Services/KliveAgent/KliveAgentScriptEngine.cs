using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.Demiurge;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Omnipotent.Services.KliveAgent
{
    /// <summary>
    /// Globals object exposed to Roslyn scripts. Every public member is directly accessible in agent scripts.
    /// </summary>
    public class ScriptGlobals
    {
        private readonly KliveAgent agentService;
        private readonly StringBuilder outputBuffer = new();

        public CancellationToken CancellationToken { get; set; }

        /// <summary>The conversation this turn runs in (set by the brain). Scheduled tasks created
        /// here fire back into the same conversation so the future turn has its context.</summary>
        public string? ConversationId { get; set; }

        public ScriptGlobals(KliveAgent agentService, CancellationToken cancellationToken = default)
        {
            this.agentService = agentService;
            CancellationToken = cancellationToken;
        }

        /// <summary>
        /// Globals for the same run after a script using these was given up on while it still ran. That script keeps
        /// these, with the run they belong to; what the run and later runs of the conversation set, print and are allowed
        /// goes to the new ones. The script may still have read outside text, so the run counts as having done so.
        /// </summary>
        internal ScriptGlobals ForNextScripts() => new(agentService, CancellationToken)
        {
            ConversationId = ConversationId, RunLedger = RunLedger, ToolJobs = ToolJobs, ScriptsLeftBehind = ScriptsLeftBehind, Authority = Authority, SkipsUnasked = SkipsUnasked,
            RunControl = RunControl, OthersRequest = OthersRequest, EarlierOutside = EarlierOutside, MarksOutsideReads = MarksOutsideReads,
            ReadOutside = true,
        };

        /// <summary>Compatibility self-reference for scripts ported from hosts that expose a Globals object.</summary>
        public dynamic Globals => this;

        /// <summary>The working notes of the run using these globals (set by the brain for each run), which
        /// the task_ledger tool reads and writes.</summary>
        internal AgentRunLedger? RunLedger { get; set; }

        /// <summary>This conversation's background tool calls (start_background_tool, and calls the brain
        /// stopped waiting for), which the tool_jobs tool reads. Lives as long as the kept script session.</summary>
        internal KliveAgentToolJobs ToolJobs { get; private init; } = new();

        /// <summary>The scripts given up on in this run or conversation that still run, which limits how many more it starts.</summary>
        internal KliveAgentScriptEngine.LeftBehind ScriptsLeftBehind { get; init; } = new();

        /// <summary>The owning agent. Internal so the brain's static tool dispatch can reach per-agent
        /// state (the Service Surface bridge) without threading it through every call.</summary>
        internal KliveAgent AgentService => agentService;

        // ── Typed helpers (KliveAgent v2, 29 Nov 2026) ──
        // v1 scripts reached services through GetService(name) → object and reflection (CallObjectMethod,
        // Dyn), and 41 % of them failed: guessed member names, binder errors, casts. With the real type the
        // compiler names the real members, and an extension method like DSharpPlus.VoiceNext's ConnectAsync
        // is simply callable.

        /// <summary>The running service of type <typeparamref name="T"/>: <c>Service&lt;KliveBotDiscord&gt;().Client</c>.</summary>
        public T Service<T>() where T : class =>
            agentService?.GetActiveServices().OfType<T>().FirstOrDefault()
            ?? throw new InvalidOperationException($"No running service of type {typeof(T).Name}. ListServices() names the running ones.");

        /// <summary>This run's cancellation: pass it to anything that waits, so Stop really stops.</summary>
        public CancellationToken Ct => CancellationToken;

        /// <summary>A field or property by name, public or not, up the type hierarchy: <c>Private(client, "_voiceStates")</c>.</summary>
        public object? Private(object target, string member)
        {
            ArgumentNullException.ThrowIfNull(target);
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            for (var type = target.GetType(); type != null; type = type.BaseType)
            {
                if (type.GetField(member, all) is { } field) return field.GetValue(field.IsStatic ? null : target);
                if (type.GetProperty(member, all) is { GetMethod: not null } property) return property.GetValue(target);
            }
            throw new MissingMemberException($"{target.GetType().Name} has no field or property \"{member}\".");
        }

        /// <summary>What the current run may do, which the action policy and the tasks it schedules go by (set by the
        /// engines). Null in a script no agent run started: nothing was asked for.</summary>
        internal V2.V2RunAuthority? Authority { get; set; }

        /// <summary>Set for a run nobody is waiting on: a route that deletes, spends or messages is called only when the
        /// run was given that.</summary>
        internal bool SkipsUnasked { get; set; }

        /// <summary>Set by v1's brain once text other people may have written has reached the run (it read some, files came
        /// with it, or the request isn't Klives's own): what it saves from then on is marked unreviewed, as v2 does.</summary>
        internal bool ReadOutside
        {
            get => readOutside || OthersRequest;
            set
            {
                readOutside = value;
                if (value && RunControl is { } run) run.ReadOutside = true;
            }
        }
        private volatile bool readOutside;

        /// <summary>The run these globals serve, whose record keeps that it read outside text for a continuation after a restart.</summary>
        internal AgentChatRunControl? RunControl { get; set; }

        /// <summary>The request isn't Klives's own (v1). Part of <see cref="ReadOutside"/>, which a script's result is not marked by.</summary>
        internal bool OthersRequest { get; set; }

        /// <summary>Whether the run itself has read outside text, whoever asked for it.</summary>
        internal bool HasReadOutside => readOutside;

        /// <summary>A script of an earlier turn showed the conversation outside text (v1). For what is saved only: it takes
        /// nothing from what the run, or a task it schedules, may do.</summary>
        internal bool EarlierOutside { get; set; }

        internal bool SavesUnreviewed => ReadOutside || EarlierOutside;

        /// <summary>Set for v1's scripts: a service or route they reach that carries other people's text sets
        /// <see cref="ReadOutside"/>, whatever way its name was put together. v2 and Stewards judge their scripts themselves.</summary>
        internal bool MarksOutsideReads { get; set; }

        private void NoteReached(string? service, string? member = null)
        {
            if (MarksOutsideReads && KliveAgentOutsideContent.ServiceCarriesOutsideText(service, member)) ReadOutside = true;
        }

        internal const string SavedUnreviewed = "Saved as unreviewed: this conversation read outside content or wasn't Klives's own request, so it isn't put in later "
            + "prompts unless Klives adds it to memory himself. recall_memories still finds it.";

        /// <summary>
        /// Calls an Omnipotent route as Klives: <c>var r = await Route("GET", "/api/omnitrader/deployments");</c>
        /// then <c>r.Json</c>, <c>r.Text</c>, <c>r.Status</c>. Only registered routes; deleting data, moving money and
        /// messaging someone not named in the request are refused here as they are for call_route.
        /// </summary>
        public async Task<V2.RouteResponse> Route(string method, string path, object? query = null, object? body = null)
        {
            var runtime = agentService?.V2 ?? throw new InvalidOperationException("KliveAgent is still starting.");
            var catalog = await runtime.GetCatalogAsync(CancellationToken);
            string verb = (method ?? "GET").Trim().ToUpperInvariant();
            var route = catalog.Route(verb, path)
                        ?? throw new InvalidOperationException($"No route {verb} {path}. Closest: {string.Join(", ", catalog.NearRoutes(path))}.");
            if (SavesUnreviewed && KliveAgentOutsideContent.IsMemoryAddRoute(verb, path)) throw new InvalidOperationException(KliveAgentOutsideContent.SaveItYourself);
            // No agent run behind it (a Steward's script): sign-off routes stay as reachable as other writes.
            var decision = V2.ActionPolicy.ForRoute(route, Authority?.PolicyKinds ?? V2.ActionKinds.Approve);
            if (decision.Verdict != V2.PolicyVerdict.Allow)
            {
                // A policy decision is the route's answer, not a script failure: the same refusal text every
                // caller returns, delivered as r.Status/r.Text (403 for what nothing may unlock, 424 for what
                // is held for Klives) instead of an exception a catch-less script loses.
                string refusal = decision.Verdict == V2.PolicyVerdict.Refuse || Authority == null ? $"{route.Id} was not called: {decision.Reason}."
                    : Authority.KlivesWaits ? $"{route.Id} was not called: {decision.Reason}. If the request needs it, make this call with the {Authority.RouteTool} tool instead."
                    : Authority.Skip("Route " + route.Id, decision.Reason!);
                return new V2.RouteResponse(decision.Verdict == V2.PolicyVerdict.Refuse || Authority == null ? 403 : 424, refusal, null, 0);
            }
            if (MarksOutsideReads && KliveAgentOutsideContent.RouteCarriesOutsideText(route.Path + " " + path)) ReadOutside = true;
            return await runtime.Routes.CallAsync(verb, path.StartsWith('/') ? path : "/" + path,
                query == null ? null : query as Newtonsoft.Json.Linq.JObject ?? Newtonsoft.Json.Linq.JObject.FromObject(query),
                body == null ? null : body as Newtonsoft.Json.Linq.JToken ?? Newtonsoft.Json.Linq.JToken.FromObject(body),
                TimeSpan.FromMinutes(5), CancellationToken);
        }

        // ── Symbol Discovery ──

        /// <summary>
        /// A compact, always-accurate reference for the script API a run_script/execute_csharp turn
        /// sees: a curated preamble of the mistakes that fail most when the signatures are guessed
        /// (the CS1503/CS0103/CS1061 loops that burned whole wakes), followed by the real signatures
        /// reflected off <paramref name="globalsType"/> (defaults to this type, but the Demiurge host
        /// passes its WorkScriptGlobals so its file/Output helpers show too). Reflection means the
        /// signatures can never drift from the code; a test asserts every public method is covered.
        /// </summary>
        public static string BuildApiReference(Type? globalsType = null)
        {
            globalsType ??= typeof(ScriptGlobals);

            var sb = new StringBuilder();
            sb.AppendLine("SCRIPT API (run_script / execute_csharp) — exact signatures. These are the calls that fail most when guessed:");
            sb.AppendLine("• GetService(\"KliveMail\") returns the service OBJECT. GetServiceMember takes a STRING type name + member name — GetServiceMember(\"KliveMail\",\"Repo\"), NOT GetServiceMember(svcObject,\"Repo\") (that is CS1503 object→string).");
            sb.AppendLine("• await RunBash(cmd) / RunPowerShell(cmd) — they return Task<string>. In Demiurge, Output(RunBash(cmd)) is also supported and awaits/unpacks it.");
            sb.AppendLine("• GetObjectMembers(obj) returns AgentObjectMember with .Name, .Kind/.MemberType and .Type/.TypeName. Invoke with CallObjectMethod(obj,\"Method\",args); read a field/prop with GetObjectMember(obj,\"Name\"). Never dot-access on a boxed object.");
            sb.AppendLine("• Locals do NOT persist across separate run_script blocks unless the prior block COMPILED — chain discovery + action + Output(...) in ONE block.");
            sb.AppendLine("• Prefer first-class tools over reflecting into services: klivemail_* for email, account_* for logins, ensure_desktop_ready before browser work, http_request, read_file/write_file.");
            sb.AppendLine("Signatures (one line per method; +N marks additional overloads):");

            var methods = globalsType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.DeclaringType != typeof(object) && !m.IsSpecialName && !m.Name.StartsWith('<'))
                .Where(m => m.GetCustomAttribute<ObsoleteAttribute>() == null) // retired names stay callable, unadvertised
                .GroupBy(m => m.Name)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var group in methods)
            {
                var best = group.OrderByDescending(m => m.GetParameters().Length).First();
                string pars = string.Join(", ", best.GetParameters().Select(p => $"{FriendlyTypeName(p.ParameterType)} {p.Name}"));
                int extra = group.Count() - 1;
                string overloads = extra > 0 ? $"  (+{extra} overload{(extra > 1 ? "s" : "")})" : "";
                sb.AppendLine($"  {best.Name}({pars}) -> {FriendlyTypeName(best.ReturnType)}{overloads}");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Readable C# type name for the API reference (Task&lt;string&gt;, List&lt;ServiceInfo&gt;, int?, string[]).</summary>
        private static string FriendlyTypeName(Type t)
        {
            if (t == typeof(void)) return "void";
            if (t == typeof(string)) return "string";
            if (t == typeof(bool)) return "bool";
            if (t == typeof(int)) return "int";
            if (t == typeof(long)) return "long";
            if (t == typeof(double)) return "double";
            if (t == typeof(object)) return "object";
            if (Nullable.GetUnderlyingType(t) is Type underlying) return FriendlyTypeName(underlying) + "?";
            if (t.IsArray) return FriendlyTypeName(t.GetElementType()!) + "[]";
            if (t.IsGenericType)
            {
                string name = t.Name;
                int tick = name.IndexOf('`');
                if (tick >= 0) name = name[..tick];
                return $"{name}<{string.Join(", ", t.GetGenericArguments().Select(FriendlyTypeName))}>";
            }
            return t.Name;
        }

        /// <summary>List all active OmniServices as structured objects. Use TypeName/Name properties directly.</summary>
        public List<ServiceInfo> ListServices()
        {
            if (agentService == null) return new List<ServiceInfo>();

            return agentService.GetActiveServices()
                .Where(s => s.IsServiceActive())
                .Select(s => new ServiceInfo
                {
                    Name     = s.GetName(),
                    TypeName = s.GetType().Name,
                    Uptime   = FormatUptime(s.GetServiceUptime())
                })
                .ToList();
        }

        /// <summary>"3d 02:00:00" past a day: a bare hh:mm:ss drops the days, so a service up three days read as just restarted.</summary>
        internal static string FormatUptime(TimeSpan uptime)
            => uptime.Days > 0 ? $@"{uptime.Days}d {uptime:hh\:mm\:ss}" : uptime.ToString(@"hh\:mm\:ss");

        // ── Demiurge bridge (delegate long-running work to the autonomous task force) ──
        // Demiurge is part of KliveAgent (same shared memory). These let the interactive assistant
        // spin up, inspect and steer autonomous Stewards without hand-reflecting the Demiurge internals.

        private Omnipotent.Services.Demiurge.Demiurge? GetDemiurgeService()
            => agentService?.GetActiveServices()
                .OfType<Omnipotent.Services.Demiurge.Demiurge>()
                .FirstOrDefault(s => s.IsServiceActive());

        /// <summary>Create and start an autonomous Steward (a goal + a budget). Returns the new Steward's ID, or an error string.</summary>
        public async Task<string> CreateSteward(string name, string goal, double tokenBudgetUsd,
            double moneyBudgetUsd = 0, double moneyAutonomousThresholdUsd = 0, int subAgentCap = 5)
        {
            var demiurge = GetDemiurgeService();
            if (demiurge == null) return "Demiurge service is not available.";
            try
            {
                var p = await demiurge.CreateStewardAsync(name, goal, tokenBudgetUsd, moneyBudgetUsd, moneyAutonomousThresholdUsd, subAgentCap);
                return p.StewardID;
            }
            catch (Exception ex) { return $"Failed to create Steward: {ex.Message}"; }
        }

        /// <summary>Create a durable, independently-running job linked to this conversation. The
        /// website keeps showing it after navigation/restart and notifies Klives with its result.</summary>
        public async Task<string> CreateLongTermJob(string name, string goal, double tokenBudgetUsd = 10,
            double moneyBudgetUsd = 0, double moneyAutonomousThresholdUsd = 0, int subAgentCap = 3)
        {
            try
            {
                var job = await agentService.CreateLongTermJobAsync(new AgentLongTermJobRequest
                {
                    ClientJobId = "agentjob_" + Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes(
                            $"{ConversationId ?? "standalone"}\n{name}\n{goal}")))
                        .Substring(0, 40).ToLowerInvariant(),
                    Name = name,
                    Goal = goal,
                    ConversationId = ConversationId,
                    TokenBudgetUsd = tokenBudgetUsd,
                    MoneyBudgetUsd = moneyBudgetUsd,
                    MoneyAutonomousThresholdUsd = moneyAutonomousThresholdUsd,
                    SubAgentCap = subAgentCap
                });
                return $"Long-term job {job.JobId} accepted (Steward {job.StewardId}, status {job.Status}).";
            }
            catch (Exception ex)
            {
                return $"Failed to create long-term job: {ex.Message}";
            }
        }

        /// <summary>List every Steward with a one-line status (id, name, status, budget, active agents, last event).</summary>
        public string ListStewards()
        {
            var demiurge = GetDemiurgeService();
            if (demiurge == null) return "Demiurge service is not available.";
            var all = demiurge.Store.ListStewards();
            if (all.Count == 0) return "No Stewards.";
            return string.Join("\n", all.Select(p => demiurge.DescribeStewardStatus(p.StewardID)));
        }

        /// <summary>Send a message to a Steward's Commander — steers a live wake or wakes it. Returns confirmation.</summary>
        public string SteerSteward(string stewardID, string message)
        {
            var demiurge = GetDemiurgeService();
            if (demiurge == null) return "Demiurge service is not available.";
            var receipt = demiurge.MessageStewardWithReceipt(
                stewardID, message, StewardDirectiveKind.Steering);
            if (!receipt.Accepted)
                return receipt.Reason ?? $"No Steward with ID {stewardID}.";
            return receipt.Status == "delivered"
                ? $"Steward command {receipt.DirectiveID} was persisted and delivered to wake {receipt.WakeID}."
                : $"Steward command {receipt.DirectiveID} was persisted and is {receipt.Status}: {receipt.Reason ?? "awaiting a runnable wake"}.";
        }

        /// <summary>Get a single Steward's current status/budget/agent summary.</summary>
        public string GetStewardStatus(string stewardID)
        {
            var demiurge = GetDemiurgeService();
            if (demiurge == null) return "Demiurge service is not available.";
            return demiurge.DescribeStewardStatus(stewardID) ?? $"No Steward with ID {stewardID}.";
        }

        // Names from before Projects became Demiurge, so remembered scripts and shortcuts keep
        // running. [Obsolete] keeps them out of the API reference the agent reads.
        [Obsolete("Use CreateSteward.")]
        public Task<string> CreateProject(string name, string goal, double tokenBudgetUsd,
            double moneyBudgetUsd = 0, double moneyAutonomousThresholdUsd = 0, int subAgentCap = 5)
            => CreateSteward(name, goal, tokenBudgetUsd, moneyBudgetUsd, moneyAutonomousThresholdUsd, subAgentCap);
        [Obsolete("Use ListStewards.")]
        public string ListProjects() => ListStewards();
        [Obsolete("Use SteerSteward.")]
        public string SteerProject(string projectID, string message) => SteerSteward(projectID, message);
        [Obsolete("Use GetStewardStatus.")]
        public string GetProjectStatus(string projectID) => GetStewardStatus(projectID);

        // ── KliveRAG bridge (cross-system knowledge retrieval + live web) ──
        // KliveRAG indexes Demiurge history, KliveAgent conversations/memories, Omniscience facts, repo
        // docs and cached web pages. These give the agent semantic recall across all of them, plus live web.

        private Omnipotent.Services.KliveRAG.KliveRAG? GetRagService()
            => agentService?.GetActiveServices()
                .OfType<Omnipotent.Services.KliveRAG.KliveRAG>()
                .FirstOrDefault(s => s.IsServiceActive());

        private Omnipotent.Services.AccountRegistry.AccountRegistry? GetAccountRegistry()
            => agentService?.GetActiveServices()
                .OfType<Omnipotent.Services.AccountRegistry.AccountRegistry>()
                .FirstOrDefault(s => s.IsServiceActive());

        /// <summary>List accounts in the GLOBAL shared registry (all Stewards + KliveAgent). ALWAYS call
        /// before signing up on any service — an account may already exist. Metadata + {account:...} refs
        /// only; secret values are never shown.</summary>
        public async Task<string> ListAccounts(string? service = null)
        {
            var reg = GetAccountRegistry();
            if (reg == null) return "Account registry unavailable.";
            try { return await reg.DescribeAccountsAsync("KliveAgent", service); }
            catch (Exception ex) { return $"Account list failed: {ex.Message}"; }
        }

        /// <summary>Record an account you created on an external service into the GLOBAL shared registry so
        /// no Steward re-creates it. Secrets are encrypted and never shown back; reference them as
        /// {account:&lt;service&gt;/&lt;field&gt;}. Duplicate on a service is refused unless allowDuplicate=true + reason.</summary>
        public async Task<string> RegisterAccount(string service, string username, string? email,
            Dictionary<string, string>? secrets, string? description = null, bool allowDuplicate = false, string? reason = null)
        {
            var reg = GetAccountRegistry();
            if (reg == null) return "Account registry unavailable.";
            try { return await reg.RegisterAccountAsync(service, username, email, secrets, description, "KliveAgent", "KliveAgent", allowDuplicate, reason); }
            catch (Exception ex) { return $"Account register failed: {ex.Message}"; }
        }

        /// <summary>Update an account in the shared registry, found by service (+ username when the service
        /// has several): add/replace a named secret (stored encrypted, never shown back — "{generate}"
        /// mints a strong password), change status (active/dead/banned) or notes.</summary>
        public Task<string> UpdateAccount(string service, string? username = null, string? addSecretName = null,
            string? addSecretValue = null, string? status = null, string? notes = null,
            string? newUsername = null, string? newEmail = null)
        {
            var reg = GetAccountRegistry();
            if (reg == null) return Task.FromResult("Account registry unavailable.");
            try
            {
                var candidates = reg.List(service);
                if (!string.IsNullOrWhiteSpace(username))
                    candidates = candidates.Where(a => string.Equals(a.Username, username.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
                if (candidates.Count == 0)
                    return Task.FromResult($"No registered account for '{service}'{(string.IsNullOrWhiteSpace(username) ? "" : $" / '{username}'")}. account_list shows what exists; account_register adds one.");
                if (candidates.Count > 1)
                    return Task.FromResult($"'{service}' has {candidates.Count} accounts ({string.Join(", ", candidates.Select(a => a.Username))}); pass the username too.");
                var account = candidates[0];
                var done = new List<string>();
                if (!string.IsNullOrWhiteSpace(addSecretName) && addSecretValue != null
                    && reg.AddSecret(account.AccountID, addSecretName.Trim(), addSecretValue))
                    done.Add($"secret '{addSecretName.Trim()}' (type it as {{account:{account.ServiceKey}/{account.Username}/{addSecretName.Trim()}}})");
                if (!string.IsNullOrWhiteSpace(status)
                    && Enum.TryParse<Omnipotent.Services.AccountRegistry.AccountStatus>(status.Trim(), true, out var parsed)
                    && reg.UpdateStatus(account.AccountID, parsed))
                    done.Add($"status={parsed}");
                if (notes != null && reg.UpdateNotes(account.AccountID, notes)) done.Add("notes");
                if (!string.IsNullOrWhiteSpace(newUsername) && reg.Store.UpdateUsername(account.AccountID, newUsername))
                    done.Add($"username={newUsername.Trim()}");
                if (!string.IsNullOrWhiteSpace(newEmail))
                {
                    if (reg.Store.UpdateEmail(account.AccountID, newEmail.Trim()))
                    {
                        done.Add($"email={newEmail.Trim()}");
                        var updated = reg.Get(account.AccountID);
                        if (updated != null) _ = reg.EnsureMailboxForAccountAsync(updated);
                    }
                }
                reg.ClaimForOwner(account.AccountID, "KliveAgent");
                return Task.FromResult(done.Count == 0
                    ? $"Nothing changed on {account.ServiceKey} · {account.Username} — pass addSecretName+addSecretValue, status or notes."
                    : $"Updated {account.ServiceKey} · {account.Username}: {string.Join(", ", done)}. Secret values are never shown back.");
            }
            catch (Exception ex) { return Task.FromResult($"Account update failed: {ex.Message}"); }
        }

        /// <summary>Message Klives directly (Discord DM + a website result entry) — when he asked to be
        /// messaged, or for something he must know before this run ends. Never put secrets in it.</summary>
        public Task<string> NotifyKlives(string message) => agentService.NotifyKlivesAsync(message, ConversationId);

        /// <summary>Semantic + lexical search across Klives' whole knowledge base (Demiurge, KliveAgent memory,
        /// Omniscience, repo docs, cached web). Returns cited results; follow up with ReadKnowledgeDoc(docId).
        /// Set includeMessages to also search Omniscience's raw message corpus.</summary>
        public async Task<string> SearchKnowledge(string query, int maxResults = 8, bool includeMessages = true)
        {
            var rag = GetRagService();
            if (rag == null) return "Knowledge service (KliveRAG) is not available.";
            try { return await rag.FormatSearchForToolAsync(query, maxResults, null, includeMessages, 800); }
            catch (Exception ex) { return $"Knowledge search failed: {ex.Message}"; }
        }

        /// <summary>Fetch the full text of a knowledge document by its doc id (the "doc:..." shown in search results).</summary>
        public string ReadKnowledgeDoc(string docId, int maxTokens = 1500)
        {
            var rag = GetRagService();
            if (rag == null) return "Knowledge service (KliveRAG) is not available.";
            try { return rag.GetDoc(docId, Math.Clamp(maxTokens, 200, 3000)) ?? $"No document with id '{docId}'."; }
            catch (Exception ex) { return $"Read failed: {ex.Message}"; }
        }

        /// <summary>Search the LIVE web via the self-hosted SearXNG engine (no API key). Set fetchTop &gt; 0 to
        /// also download+index the top N pages so their full text is searchable via ReadKnowledgeDoc.</summary>
        public async Task<string> WebSearch(string query, int maxResults = 6, int fetchTop = 2, string? timeRange = null)
        {
            var rag = GetRagService();
            if (rag == null) return "Knowledge service (KliveRAG) is not available.";
            try { return await rag.WebSearchAsync(query, maxResults, fetchTop, timeRange); }
            catch (Exception ex) { return $"Web search failed: {ex.Message}"; }
        }

        /// <summary>Fetch one web page, extract its readable text, index it, and return the text.</summary>
        public async Task<string> WebFetch(string url)
        {
            var rag = GetRagService();
            if (rag == null) return "Knowledge service (KliveRAG) is not available.";
            try { return await rag.WebFetchAsync(url); }
            catch (Exception ex) { return $"Web fetch failed: {ex.Message}"; }
        }

        // Reflection-derived schemas are immutable for the process lifetime, so memoize them across ALL
        // sessions (static). GetTypeSchema is called repeatedly across a task's iterations and across tasks;
        // this skips the reflection walk after the first lookup for a given type name.
        private static readonly ConcurrentDictionary<string, AgentTypeSchema> TypeSchemaCache = new(StringComparer.Ordinal);

        /// <summary>Get a machine-readable schema of a type including public methods, properties, and fields.</summary>
        public AgentTypeSchema? GetTypeSchema(string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName)) return null;
            if (TypeSchemaCache.TryGetValue(typeName, out var cached)) return cached;
            var schema = BuildTypeSchema(typeName);
            if (schema != null) TypeSchemaCache[typeName] = schema; // only cache resolved types, never a transient miss
            return schema;
        }

        private AgentTypeSchema? BuildTypeSchema(string typeName)
        {
            var type = ResolveType(typeName);
            if (type == null) return null;

            var schema = new AgentTypeSchema
            {
                Name = type.Name,
                FullName = type.FullName,
                BaseType = type.BaseType?.Name,
                Interfaces = type.GetInterfaces()
                    .Select(i => i.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(i => i)
                    .ToList()
            };

            schema.Methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                .OrderBy(m => m.Name)
                .ThenBy(m => m.GetParameters().Length)
                .Select(m =>
                {
                    var parameters = m.GetParameters()
                        .Select(p => new AgentTypeParameterSchema
                        {
                            Name = p.Name ?? string.Empty,
                            Type = SimplifyTypeName(p.ParameterType),
                            HasDefaultValue = p.HasDefaultValue,
                            DefaultValue = p.HasDefaultValue ? (p.DefaultValue?.ToString() ?? "null") : null,
                        })
                        .ToList();
                    var returnType = SimplifyTypeName(m.ReturnType);
                    var renderedParams = string.Join(", ", parameters.Select(p =>
                        $"{p.Type} {p.Name}" + (p.HasDefaultValue ? $" = {p.DefaultValue ?? "null"}" : "")));
                    return new AgentTypeMethodSchema
                    {
                        Name = m.Name,
                        DeclaringType = m.DeclaringType?.Name ?? type.Name,
                        ReturnType = returnType,
                        // One-shot, ready-to-call signature so callers never need GetMethodDocumentation per method.
                        Signature = $"{m.Name}({renderedParams}) -> {returnType}",
                        IsStatic = m.IsStatic,
                        Parameters = parameters
                    };
                })
                .ToList();

            schema.Properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(p => !p.IsSpecialName)
                .OrderBy(p => p.Name)
                .Select(p => new AgentTypePropertySchema
                {
                    Name = p.Name,
                    DeclaringType = p.DeclaringType?.Name ?? type.Name,
                    Type = SimplifyTypeName(p.PropertyType),
                    CanRead = p.CanRead,
                    CanWrite = p.CanWrite,
                    IsStatic = (p.GetMethod ?? p.SetMethod)?.IsStatic == true,
                })
                .ToList();

            schema.Fields = type.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .OrderBy(f => f.Name)
                .Select(f => new AgentTypeFieldSchema
                {
                    Name = f.Name,
                    DeclaringType = f.DeclaringType?.Name ?? type.Name,
                    Type = SimplifyTypeName(f.FieldType),
                    IsStatic = f.IsStatic,
                })
                .ToList();

            return schema;
        }

        /// <summary>Get full type info: all public methods and properties for a service or any loaded type.</summary>
        public string GetTypeInfo(string typeName)
        {
            var schema = GetTypeSchema(typeName);
            if (schema == null) return $"Type '{typeName}' not found. Use SearchSymbols(\"{typeName}\") to find it.";

            var sb = new StringBuilder();
            sb.AppendLine($"Type: {schema.FullName}");
            sb.AppendLine($"  Base: {schema.BaseType ?? "none"}");
            if (schema.Interfaces.Count > 0)
                sb.AppendLine($"  Implements: {string.Join(", ", schema.Interfaces)}");

            if (schema.Methods.Count > 0)
            {
                sb.AppendLine("  Methods:");
                foreach (var m in schema.Methods)
                {
                    var pars = string.Join(", ", m.Parameters.Select(p =>
                        $"{p.Type} {p.Name}" + (p.HasDefaultValue ? $" = {p.DefaultValue ?? "null"}" : "")));
                    sb.AppendLine($"    {m.Name}({pars}) -> {m.ReturnType}");
                }
            }

            if (schema.Properties.Count > 0)
            {
                sb.AppendLine("  Properties:");
                foreach (var p in schema.Properties)
                {
                    var access = (p.CanRead ? "get" : "") + (p.CanRead && p.CanWrite ? ";" : "") + (p.CanWrite ? "set" : "");
                    sb.AppendLine($"    {p.Name}: {p.Type} {{ {access} }}");
                }
            }

            if (schema.Fields.Count > 0)
            {
                sb.AppendLine("  Fields:");
                foreach (var f in schema.Fields)
                    sb.AppendLine($"    {f.Name}: {f.Type}");
            }

            return sb.ToString();
        }

        /// <summary>Get detailed signature info for a specific method, including parameter types and XML doc summary if available.</summary>
        public string GetMethodSignature(string typeName, string methodName)
        {
            var type = ResolveType(typeName);
            if (type == null) return $"Type '{typeName}' not found.";

            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (methods.Count == 0)
                return $"Method '{methodName}' not found on type '{typeName}'. Use GetTypeInfo(\"{typeName}\") to see available methods.";

            var sb = new StringBuilder();
            foreach (var m in methods)
            {
                var access = m.IsPublic ? "public" : m.IsFamily ? "protected" : "private";
                var modifiers = (m.IsStatic ? "static " : "") + (m.IsVirtual ? "virtual " : "") + (m.IsAbstract ? "abstract " : "");
                sb.AppendLine($"{access} {modifiers}{SimplifyTypeName(m.ReturnType)} {m.Name}(");

                var pars = m.GetParameters();
                for (int i = 0; i < pars.Length; i++)
                {
                    var p = pars[i];
                    var defaultStr = p.HasDefaultValue ? $" = {p.DefaultValue ?? "null"}" : "";
                    var comma = i < pars.Length - 1 ? "," : "";
                    sb.AppendLine($"    {SimplifyTypeName(p.ParameterType)} {p.Name}{defaultStr}{comma}");
                }

                sb.AppendLine(")");
                if (methods.Count > 1) sb.AppendLine("---");
            }

            return sb.ToString();
        }

        /// <summary>Search for types, methods, or properties by keyword across all loaded assemblies in the Omnipotent namespace.</summary>
        public string SearchSymbols(string query, int maxResults = 25)
        {
            if (string.IsNullOrWhiteSpace(query)) return "Query cannot be empty.";

            var results = new List<string>();

            foreach (var asm in GetOmnipotentAssemblies())
            {
                var types = SafeGetTypes(asm);

                foreach (var type in types)
                {
                    if (type.Namespace == null || !type.Namespace.Contains("Omnipotent")) continue;

                    // Match type name
                    if (type.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        results.Add($"[Type] {type.FullName}");
                    }

                    // Match methods
                    try
                    {
                        foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        {
                            if (m.IsSpecialName) continue;
                            if (m.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                            {
                                var pars = string.Join(", ", m.GetParameters().Select(p => SimplifyTypeName(p.ParameterType)));
                                results.Add($"[Method] {type.Name}.{m.Name}({pars}) -> {SimplifyTypeName(m.ReturnType)}");
                            }
                        }
                    }
                    catch { }

                    // Match properties
                    try
                    {
                        foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        {
                            if (p.IsSpecialName) continue;
                            if (p.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                                results.Add($"[Property] {type.Name}.{p.Name}: {SimplifyTypeName(p.PropertyType)}");
                        }
                    }
                    catch { }

                    if (results.Count >= maxResults) break;
                }

                if (results.Count >= maxResults) break;
            }

            if (results.Count == 0) return $"No symbols matching '{query}' found in Omnipotent assemblies.";
            return string.Join("\n", results.Take(maxResults));
        }

        /// <summary>Browse all types in a given namespace.</summary>
        public string BrowseNamespace(string namespaceName, int maxResults = 30)
        {
            var results = new List<string>();

            foreach (var asm in GetOmnipotentAssemblies())
            {
                var types = SafeGetTypes(asm);

                foreach (var type in types)
                {
                    if (type.Namespace != null && type.Namespace.StartsWith(namespaceName, StringComparison.OrdinalIgnoreCase) && type.IsPublic)
                    {
                        var kind = type.IsEnum ? "enum" : type.IsInterface ? "interface" : type.IsAbstract ? "abstract class" : "class";
                        results.Add($"[{kind}] {type.FullName}");
                    }

                    if (results.Count >= maxResults) break;
                }

                if (results.Count >= maxResults) break;
            }

            if (results.Count == 0) return $"No types found in namespace '{namespaceName}'.";
            return string.Join("\n", results.Take(maxResults));
        }

        /// <summary>Get the inheritance chain and all members (including inherited) for a type. Useful for understanding the full API surface.</summary>
        public string GetFullTypeHierarchy(string typeName)
        {
            var type = ResolveType(typeName);
            if (type == null) return $"Type '{typeName}' not found.";

            var sb = new StringBuilder();
            sb.AppendLine($"Hierarchy for {type.FullName}:");

            var chain = new List<Type>();
            var t = type;
            while (t != null && t != typeof(object))
            {
                chain.Add(t);
                t = t.BaseType;
            }
            chain.Reverse();
            sb.AppendLine("  " + string.Join(" → ", chain.Select(c => c.Name)));

            sb.AppendLine("\nAll public methods (including inherited):");
            var allMethods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                .OrderBy(m => m.DeclaringType?.Name).ThenBy(m => m.Name)
                .ToList();

            foreach (var m in allMethods)
            {
                var pars = string.Join(", ", m.GetParameters().Select(p => $"{SimplifyTypeName(p.ParameterType)} {p.Name}"));
                sb.AppendLine($"  [{m.DeclaringType?.Name}] {m.Name}({pars}) -> {SimplifyTypeName(m.ReturnType)}");
            }

            return sb.ToString();
        }

        /// <summary>List the explicit typed capabilities KliveAgent can execute without relying on raw reflection.</summary>
        public List<AgentCapabilityDefinition> ListAgentCapabilities(string? category = null)
        {
            if (agentService == null) return new List<AgentCapabilityDefinition>();
            return agentService.GetCapabilities(category);
        }

        /// <summary>Execute an explicit typed capability exposed by KliveAgent.</summary>
        public async Task<AgentCapabilityInvocationResult> ExecuteAgentCapabilityAsync(
            string capabilityName,
            Dictionary<string, object?>? arguments = null,
            bool confirmed = false,
            string? senderName = null,
            bool hasElevatedPermissions = false)
        {
            if (agentService == null)
                throw new InvalidOperationException("KliveAgent service is unavailable in this script context.");

            var request = new AgentCapabilityInvocationRequest
            {
                Capability = capabilityName,
                Arguments = arguments ?? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                Confirmed = confirmed
            };

            var context = new AgentCapabilityInvocationContext
            {
                SenderName = string.IsNullOrWhiteSpace(senderName) ? "KliveAgent" : senderName,
                SourceChannel = AgentSourceChannel.API,
                Confirmed = confirmed,
                HasElevatedPermissions = hasElevatedPermissions
            };

            return await agentService.ExecuteCapabilityAsync(request, context);
        }

        // ── Service Interaction ──

        /// <summary>Execute any method on any OmniService by type name and method name.</summary>
        public async Task<object?> ExecuteServiceMethod(string serviceTypeName, string methodName, params object[] args)
        {
            if (agentService == null)
                throw new InvalidOperationException("KliveAgent service is unavailable in this script context.");

            NoteReached(serviceTypeName, methodName);
            var services = agentService.GetActiveServices();
            var target = services.FirstOrDefault(s => s.GetType().Name.Equals(serviceTypeName, StringComparison.OrdinalIgnoreCase));
            if (target == null)
                throw new InvalidOperationException($"Service '{serviceTypeName}' not found among active services.");

            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            args ??= Array.Empty<object>();

            var method = ResolveMethod(target.GetType(), methodName, flags, args);
            if (method == null)
                throw new MissingMethodException($"Method '{methodName}' not found on service '{serviceTypeName}'. Use GetTypeInfo(\"{serviceTypeName}\") to see available methods.");

            var result = method.Invoke(target, args.Length > 0 ? args : null);
            if (result is Task task)
            {
                await task;
                var taskType = task.GetType();
                if (taskType.IsGenericType)
                    return taskType.GetProperty("Result")?.GetValue(task);
                return null;
            }
            return result;
        }

        /// <summary>
        /// Get the live instance of a named OmniService for direct method/field access.
        /// Match by TypeName or Name (case-insensitive). Use with CallObjectMethod / GetObjectMember.
        /// Example: var svc = GetService("KliveBotDiscord"); Log(GetObjectTypeInfo(svc));
        /// </summary>
        public object? GetService(string serviceName)
        {
            if (agentService == null)
                throw new InvalidOperationException("KliveAgent service is unavailable in this script context.");

            NoteReached(serviceName);
            return agentService.GetActiveServices()
                .FirstOrDefault(s =>
                    s.GetType().Name.Equals(serviceName, StringComparison.OrdinalIgnoreCase) ||
                    s.GetName().Equals(serviceName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Read a field or property FROM a service by member name. Use GetService() first if you want the service instance itself.</summary>
        public object? GetServiceMember(string serviceTypeName, string memberName)
        {
            if (agentService == null)
                throw new InvalidOperationException("KliveAgent service is unavailable in this script context.");

            NoteReached(serviceTypeName, memberName);
            var services = agentService.GetActiveServices();
            var target = services.FirstOrDefault(s => s.GetType().Name.Equals(serviceTypeName, StringComparison.OrdinalIgnoreCase)
                                                   || s.GetName().Equals(serviceTypeName, StringComparison.OrdinalIgnoreCase));
            if (target == null)
                throw new InvalidOperationException($"Service '{serviceTypeName}' not found among active services.");

            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            var t = target.GetType();
            while (t != null && t != typeof(object))
            {
                var field = t.GetField(memberName, flags);
                if (field != null) return field.GetValue(target);

                var prop = t.GetProperty(memberName, flags);
                if (prop != null) return prop.GetValue(target);

                t = t.BaseType;
            }

            throw new MissingMemberException($"'{memberName}' not found on service '{serviceTypeName}'.{SuggestClosest(memberName, CollectMemberNames(target.GetType()))} Use GetObjectMembers(GetService(\"{serviceTypeName}\"), \"{memberName}\") to see available members.");
        }

        /// <summary>Alias for GetServiceMember — kept for backward compatibility.</summary>
        public object? GetServiceObject(string serviceTypeName, string memberName) =>
            GetServiceMember(serviceTypeName, memberName);

        /// <summary>Get the overall Omnipotent uptime.</summary>
        public TimeSpan GetOmnipotentUptime() => agentService.GetManagerUptime();

        // ── Deep Object Navigation (private field/method access on sub-objects) ──

        private static readonly BindingFlags DeepFlags =
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        // Per-Type metadata caches for the DeepFlags discovery path (GetObjectMembers / GetObjectTypeInfo,
        // which the agent calls repeatedly). Only the MemberInfo arrays are cached — never values, which are
        // always read fresh — so this is safe and just skips redundant GetFields/GetProperties/GetMethods.
        private static readonly ConcurrentDictionary<Type, FieldInfo[]> DeepFieldCache = new();
        private static readonly ConcurrentDictionary<Type, PropertyInfo[]> DeepPropCache = new();
        private static readonly ConcurrentDictionary<Type, MethodInfo[]> DeepMethodCache = new();
        private static FieldInfo[] GetDeepFields(Type t) => DeepFieldCache.GetOrAdd(t, x => x.GetFields(DeepFlags));
        private static PropertyInfo[] GetDeepProperties(Type t) => DeepPropCache.GetOrAdd(t, x => x.GetProperties(DeepFlags));
        private static MethodInfo[] GetDeepMethods(Type t) => DeepMethodCache.GetOrAdd(t, x => x.GetMethods(DeepFlags));

        /// <summary>
        /// Read any field or property — including private ones — from any arbitrary object.
        /// Use this to navigate into sub-objects returned by GetServiceObject() or a previous GetObjectMember().
        /// Walks the full inheritance chain, so inherited private fields are reachable too.
        /// Example: var accounts = GetObjectMember(accountManager, "_accounts");
        /// </summary>
        public object? GetObjectMember(object? obj, string memberName)
        {
            obj = KliveAgentDynamic.Unwrap(obj);
            if (obj == null) throw new ArgumentNullException(nameof(obj), "Object is null — check that the previous GetServiceObject/GetObjectMember call succeeded.");
            if (string.IsNullOrWhiteSpace(memberName)) throw new ArgumentException("memberName cannot be empty.");

            var t = obj.GetType();
            while (t != null && t != typeof(object))
            {
                var field = t.GetField(memberName, DeepFlags);
                if (field != null) return field.GetValue(obj);

                var prop = t.GetProperty(memberName, DeepFlags);
                if (prop != null) return prop.GetValue(obj);

                t = t.BaseType;
            }

            throw new MissingMemberException($"'{memberName}' not found on '{obj.GetType().FullName}' or any base type.{SuggestClosest(memberName, CollectMemberNames(obj.GetType()))} Use GetObjectMembers(obj, \"{memberName}\") or GetObjectTypeInfo(obj) to see available members.");
        }

        /// <summary>
        /// Typed, NON-throwing member read — the safe way to pull a value off an `object` variable without
        /// risking CS1061 from dot-access. Walks the full inheritance chain (public + private fields and
        /// properties) and returns the value cast to T, or default(T) if obj is null, the member is missing,
        /// or the value isn't a T. Prefer this over GetObjectMember(...) when you know the type you expect.
        /// Example: var count = TryGetMember&lt;int&gt;(stats, "TotalScriptsRun");
        ///          var name  = TryGetMember&lt;string&gt;(account, "Username") ?? "(unknown)";
        /// </summary>
        public T? TryGetMember<T>(object? obj, string memberName)
        {
            obj = KliveAgentDynamic.Unwrap(obj);
            if (obj == null || string.IsNullOrWhiteSpace(memberName)) return default;

            var t = obj.GetType();
            while (t != null && t != typeof(object))
            {
                var field = t.GetField(memberName, DeepFlags);
                if (field != null) return field.GetValue(obj) is T fv ? fv : default;

                var prop = t.GetProperty(memberName, DeepFlags);
                if (prop != null && prop.GetIndexParameters().Length == 0)
                    return prop.GetValue(obj) is T pv ? pv : default;

                t = t.BaseType;
            }
            return default;
        }

        /// <summary>
        /// Invoke any method — including private and async ones — on any arbitrary object.
        /// Handles Task and Task&lt;T&gt; automatically (awaits and unwraps the result).
        /// Use this to call methods on sub-objects returned by GetServiceObject() or GetObjectMember().
        /// Example: await CallObjectMethod(accountManager, "PauseAccountAsync", "account-id-123");
        /// </summary>
        public async Task<object?> CallObjectMethod(object? obj, string methodName, params object[] args)
        {
            obj = KliveAgentDynamic.Unwrap(obj);
            if (obj == null) throw new ArgumentNullException(nameof(obj), "Object is null — check that the previous call succeeded.");
            if (string.IsNullOrWhiteSpace(methodName)) throw new ArgumentException("methodName cannot be empty.");

            args = (args ?? Array.Empty<object>()).Select(a => KliveAgentDynamic.Unwrap(a)!).ToArray();
            var method = ResolveMethod(obj.GetType(), methodName, DeepFlags, args);
            if (method == null)
                throw new MissingMethodException($"Method '{methodName}' not found on '{obj.GetType().FullName}'.{SuggestClosestMethods(methodName, obj.GetType())} Use GetObjectMembers(obj, \"{methodName}\", \"method\") to see available methods.");

            var result = method.Invoke(obj, args.Length > 0 ? args : null);
            if (result is Task task)
            {
                await task;
                var taskType = task.GetType();
                if (taskType.IsGenericType)
                    return taskType.GetProperty("Result")?.GetValue(task);
                return null;
            }
            return result;
        }

        /// <summary>
        /// Returns a human-readable summary of all public AND private fields, properties, and methods
        /// on any object's type. Use immediately after GetServiceObject() or GetObjectMember() to
        /// understand what you're holding before calling GetObjectMember/CallObjectMethod on it.
        /// Example: Log(GetObjectTypeInfo(accountManager));
        /// </summary>
        public string GetObjectTypeInfo(object? obj)
        {
            obj = KliveAgentDynamic.Unwrap(obj);
            if (obj == null) return "(null)";
            var type = obj.GetType();
            var sb = new StringBuilder();
            sb.AppendLine($"Type: {type.FullName}");
            if (type.BaseType != null && type.BaseType != typeof(object))
                sb.AppendLine($"Base: {type.BaseType.FullName}");

            var fields = GetDeepFields(type)
                .Where(f => !f.Name.Contains("BackingField") && !f.Name.StartsWith("<"))
                .OrderBy(f => f.Name);
            foreach (var f in fields)
            {
                string state = string.Empty;
                try
                {
                    var val = f.GetValue(f.IsStatic ? null : obj);
                    if (val == null) state = " = null";
                    else if (val.GetType() != f.FieldType) state = $" = {SimplifyTypeName(val.GetType())}";
                }
                catch { }
                sb.AppendLine($"  field [{(f.IsPublic ? "pub" : "prv")}] {SimplifyTypeName(f.FieldType)} {f.Name}{state}");
            }

            foreach (var p in GetDeepProperties(type)
                .Where(p => p.GetIndexParameters().Length == 0)
                .OrderBy(p => p.Name))
                sb.AppendLine($"  prop  {SimplifyTypeName(p.PropertyType)} {p.Name}");

            foreach (var m in GetDeepMethods(type)
                .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                .OrderBy(m => m.Name))
            {
                var pars = string.Join(", ", m.GetParameters().Select(p => $"{SimplifyTypeName(p.ParameterType)} {p.Name}"));
                sb.AppendLine($"  method [{(m.IsPublic ? "pub" : "prv")}] {SimplifyTypeName(m.ReturnType)} {m.Name}({pars})");
            }

            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// Filtered string view of an object's members — same as GetObjectTypeInfo(obj) but only lines
        /// whose member name contains <paramref name="filter"/> (case-insensitive), optionally without the
        /// Type/Base header. e.g. GetObjectTypeInfo(client, "Guild").
        /// </summary>
        public string GetObjectTypeInfo(object? obj, string filter, bool membersOnly = false)
        {
            obj = KliveAgentDynamic.Unwrap(obj);
            if (obj == null) return "(null)";
            var type = obj.GetType();
            var sb = new StringBuilder();
            if (!membersOnly)
            {
                sb.AppendLine($"Type: {type.FullName}");
                if (type.BaseType != null && type.BaseType != typeof(object))
                    sb.AppendLine($"Base: {type.BaseType.FullName}");
            }
            foreach (var m in GetObjectMembers(obj, filter, null))
            {
                if (m.Kind == "method")
                    sb.AppendLine($"  method [{(m.Visibility == "public" ? "pub" : "prv")}] {m.Signature}");
                else
                    sb.AppendLine($"  {(m.Kind == "field" ? "field" : "prop ")} [{(m.Visibility == "public" ? "pub" : "prv")}] {m.Type} {m.Name}");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>
        /// STRUCTURED, filterable introspection — the one-shot discovery primitive. Returns a list of
        /// AgentObjectMember you can LINQ over inline (no JSON-serialize-and-split). Methods carry a full
        /// callable .Signature. Filter by name substring and/or kind.
        ///   filter: case-insensitive substring of the member name (null = all).
        ///   kind:   "method" | "property" | "field" (also accepts "prop"); null = all.
        /// Example: var send = GetObjectMembers(client, "Channel", "method").First(m => m.Name=="GetChannelAsync");
        /// </summary>
        public List<AgentObjectMember> GetObjectMembers(object? obj, string? filter = null, string? kind = null)
        {
            var result = new List<AgentObjectMember>();
            obj = KliveAgentDynamic.Unwrap(obj);
            if (obj == null) return result;
            var type = obj.GetType();

            bool WantKind(string k) => string.IsNullOrWhiteSpace(kind)
                || kind.Equals(k, StringComparison.OrdinalIgnoreCase)
                || (k == "property" && kind.Equals("prop", StringComparison.OrdinalIgnoreCase));
            bool NameOk(string n) => string.IsNullOrWhiteSpace(filter)
                || n.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

            if (WantKind("field"))
                foreach (var f in GetDeepFields(type)
                    .Where(f => !f.Name.Contains("BackingField") && !f.Name.StartsWith("<"))
                    .OrderBy(f => f.Name))
                    if (NameOk(f.Name))
                    {
                        // Probe the live value (fields only — cheap, no getter side effects) so the agent sees
                        // null-state + the real runtime type at discovery time instead of via NullReferenceException.
                        bool? isNull = null;
                        string? runtimeType = null;
                        string? value = null;
                        try
                        {
                            var val = f.GetValue(f.IsStatic ? null : obj);
                            isNull = val == null;
                            if (val != null && val.GetType() != f.FieldType)
                                runtimeType = SimplifyTypeName(val.GetType());
                            value = SafeMemberValueString(val);
                        }
                        catch { }

                        result.Add(new AgentObjectMember { Kind = "field", Visibility = f.IsPublic ? "public" : "private", Name = f.Name, Type = SimplifyTypeName(f.FieldType), IsStatic = f.IsStatic, IsNull = isNull, RuntimeType = runtimeType, Value = value });
                    }

            if (WantKind("property"))
                foreach (var p in GetDeepProperties(type)
                    .Where(p => p.GetIndexParameters().Length == 0)
                    .OrderBy(p => p.Name))
                    if (NameOk(p.Name))
                    {
                        // Read the getter best-effort so the agent gets m.Value directly. Guarded: parameterless
                        // readable getters only, all exceptions swallowed (a throwing/lazy getter just yields null),
                        // value truncated. This kills the repeated "read each property via a separate
                        // CallObjectMethod(get_X)" pattern that balloons context on long inspection runs.
                        var getter = p.GetMethod;
                        bool? pIsNull = null;
                        string? pRuntime = null;
                        string? pValue = null;
                        if (getter != null && getter.IsPublic)
                        {
                            try
                            {
                                var val = p.GetValue(getter.IsStatic ? null : obj);
                                pIsNull = val == null;
                                if (val != null && val.GetType() != p.PropertyType) pRuntime = SimplifyTypeName(val.GetType());
                                pValue = SafeMemberValueString(val);
                            }
                            catch { }
                        }
                        result.Add(new AgentObjectMember { Kind = "property", Visibility = ((p.GetMethod ?? p.SetMethod)?.IsPublic == true) ? "public" : "private", Name = p.Name, Type = SimplifyTypeName(p.PropertyType), IsStatic = (p.GetMethod ?? p.SetMethod)?.IsStatic == true, IsNull = pIsNull, RuntimeType = pRuntime, Value = pValue });
                    }

            if (WantKind("method"))
                foreach (var m in GetDeepMethods(type)
                    .Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object))
                    .OrderBy(m => m.Name).ThenBy(m => m.GetParameters().Length))
                    if (NameOk(m.Name))
                    {
                        var pars = string.Join(", ", m.GetParameters().Select(p => $"{SimplifyTypeName(p.ParameterType)} {p.Name}"));
                        result.Add(new AgentObjectMember { Kind = "method", Visibility = m.IsPublic ? "public" : "private", Name = m.Name, Type = SimplifyTypeName(m.ReturnType), IsStatic = m.IsStatic, Signature = $"{m.Name}({pars}) -> {SimplifyTypeName(m.ReturnType)}" });
                    }

            return result;
        }

        /// <summary>Best-effort, side-effect-safe string of a discovered member value for AgentObjectMember.Value.
        /// Scalars/enums/dates render directly; collections are summarised by count (never dumped — that's what
        /// balloons context); objects with no useful ToString return null; everything is truncated.</summary>
        private string? SafeMemberValueString(object? val)
        {
            if (val == null) return null;
            try
            {
                if (val is string s) return Trunc(s);
                var t = val.GetType();
                if (t.IsPrimitive || t.IsEnum || val is decimal || val is DateTime || val is DateTimeOffset || val is TimeSpan || val is Guid)
                    return val.ToString();
                if (val is System.Collections.IEnumerable en)
                {
                    int n = 0; foreach (var _ in en) { if (++n > 1000) break; }
                    return $"{SimplifyTypeName(t)} ({n} item{(n == 1 ? "" : "s")})";
                }
                var str = val.ToString();
                if (string.IsNullOrEmpty(str) || str == t.ToString() || str == t.FullName) return null; // ToString not overridden → uninformative
                return Trunc(str);
            }
            catch { return null; }

            static string Trunc(string x) => x.Length <= 200 ? x : x.Substring(0, 200) + "…";
        }

        // ── Output ──

        // The output of the C# script running on this async flow (set by ScriptExecutionSession). A script the
        // watchdog abandoned keeps its own sink, so its lines never reach the kept session's later results.
        private static readonly AsyncLocal<StringBuilder?> runOutput = new();

        internal static void BindRunOutput(StringBuilder sink) => runOutput.Value = sink;

        private StringBuilder OutputSink => runOutput.Value ?? outputBuffer;

        private void AppendOutput(string line)
        {
            var sink = OutputSink;
            lock (sink) sink.AppendLine(line);
        }

        /// <summary>Log a message to the script output buffer (returned to the LLM).</summary>
        public void Log(string message)
        {
            AppendOutput(message);
        }

        /// <summary>Log any value: a collection prints one item per line, an object without a useful
        /// ToString prints as compact JSON. (Log used to take only a string, and Log(list) was one of the
        /// commonest compile errors.)</summary>
        public void Log(object? value)
        {
            AppendOutput(KliveAgentDynamic.Describe(value));
        }

        // ── Run-time member access ──

        /// <summary>
        /// Use a value typed <c>object</c> as if you knew its type: members are looked up when the script
        /// runs, non-public ones included, and a wrong name answers with the closest real ones.
        /// Use it for anything GetService / GetObjectMember / CallObjectMethod returned, and for
        /// Omnipotent types a script cannot name (most are internal).
        /// Example: var store = Dyn(GetService("OmniTumblr")).Store; Log(store.Connections.Count);
        ///          await store.FlushAsync();   store.Mutate((Action&lt;dynamic&gt;)(s =&gt; s.Paused = true));
        /// </summary>
        public dynamic? Dyn(object? value) => KliveAgentDynamic.Wrap(value);

        /// <summary>Dyn(GetService(name)), failing with the closest service names when there is no such service.</summary>
        public dynamic Svc(string serviceName)
        {
            var service = GetService(serviceName);
            if (service != null) return KliveAgentDynamic.Wrap(service)!;
            var names = agentService?.GetActiveServices().SelectMany(s => new[] { s.GetType().Name, s.GetName() }) ?? Array.Empty<string>();
            var close = KliveAgentNames.Closest(serviceName, names, 4);
            throw new InvalidOperationException($"No active service named '{serviceName}'."
                + (close.Count > 0 ? $" Did you mean: {string.Join(", ", close)}?" : " ListServices() shows the active ones."));
        }

        /// <summary>The object behind a Dyn(...) value, for passing to reflection or a typed method.</summary>
        public object? Raw(object? value) => KliveAgentDynamic.Unwrap(value);

        /// <summary>
        /// Await helper for scripts. A script reads <c>await (</c> as a call to a method named await, so
        /// write <c>await Aw((Task&lt;int&gt;)x)</c> rather than <c>await (Task&lt;int&gt;)x</c>. With a value
        /// typed <c>object</c> it awaits it if it is a task and passes it through otherwise.
        /// </summary>
        public Task<T> Aw<T>(Task<T> task) => task;

        /// <inheritdoc cref="Aw{T}(Task{T})"/>
        public Task Aw(Task task) => task;

        /// <inheritdoc cref="Aw{T}(Task{T})"/>
        public async Task<dynamic?> Aw(object? value)
        {
            if (KliveAgentDynamic.AsTask(value) is not { } task) return value;
            await task;
            return KliveAgentDynamic.WrapHidden(KliveAgentDynamic.TaskResult(task, null));
        }

        /// <summary>Get all logged output.</summary>
        public string GetOutput()
        {
            var sink = OutputSink;
            lock (sink) return sink.ToString();
        }

        /// <summary>Get the current script output and clear it for the next script block.</summary>
        public string TakeOutput()
        {
            var sink = OutputSink;
            string output;
            lock (sink)
            {
                output = sink.ToString();
                sink.Clear();
            }
            return output.TrimEnd();
        }

        // ── Host shell (runs on the machine Omnipotent itself runs on) ──

        /// <summary>
        /// Run a PowerShell script on the HOST and return exit code + stdout + stderr as one string.
        /// Runs in Omnipotent's own security context (elevated if Omnipotent is). Prefers pwsh, falls
        /// back to Windows PowerShell. Use for real host operations: installs, service control, git,
        /// file system, diagnostics. Times out (default 120s) and kills the whole process tree.
        /// </summary>
        public async Task<string> RunPowerShell(string script, int timeoutSeconds = 120)
        {
            if (string.IsNullOrWhiteSpace(script)) return "Provide a PowerShell script.";
            if (KliveAgentBrain.ShellHardLine(script, null) is { } refused) return $"Not run: {refused}.";
            var result = await HostShell.RunPowerShellAsync(script, TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 900)), ct: CancellationToken);
            return result.Format();
        }

        /// <summary>
        /// Run a Bash script on the HOST (WSL/Git Bash) and return exit code + stdout + stderr as
        /// one string. Same host security context and timeout semantics as <see cref="RunPowerShell"/>.
        /// Returns a clear message if no bash is installed.
        /// </summary>
        public async Task<string> RunBash(string script, int timeoutSeconds = 120)
        {
            if (string.IsNullOrWhiteSpace(script)) return "Provide a bash script.";
            if (KliveAgentBrain.ShellHardLine(script, null) is { } refused) return $"Not run: {refused}.";
            var result = await HostShell.RunBashAsync(script, TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 900)), ct: CancellationToken);
            return result.Format();
        }

        /// <summary>Compatibility alias for agents that use the customary Async suffix.</summary>
        public Task<string> RunBashAsync(string script, int timeoutSeconds = 120) => RunBash(script, timeoutSeconds);

        /// <summary>Compatibility alias for agents that use the customary Async suffix.</summary>
        public Task<string> RunPowerShellAsync(string script, int timeoutSeconds = 120) => RunPowerShell(script, timeoutSeconds);

        /// <summary>Convert a boxed scalar/result to a predictable string without compile-time casts.</summary>
        public string AsString(object? value) => KliveAgentDynamic.Unwrap(value)?.ToString() ?? "";

        /// <summary>Cycle-tolerant, size-bounded JSON for diagnostic inspection of reflected objects.</summary>
        public string ToSafeJson(object? value, bool indented = true, int maxChars = 20_000)
        {
            value = KliveAgentDynamic.Unwrap(value);
            string json = Newtonsoft.Json.JsonConvert.SerializeObject(value,
                indented ? Newtonsoft.Json.Formatting.Indented : Newtonsoft.Json.Formatting.None,
                new Newtonsoft.Json.JsonSerializerSettings
                {
                    ReferenceLoopHandling = Newtonsoft.Json.ReferenceLoopHandling.Ignore,
                    Error = (_, args) => args.ErrorContext.Handled = true,
                    MaxDepth = 8,
                });
            int cap = Math.Clamp(maxChars, 256, 100_000);
            return json.Length <= cap ? json : json[..(cap - 1)] + "…";
        }

        // ── Memory ──

        /// <summary>Save a persistent memory entry so you can recall it in future conversations. Returns the memory id.</summary>
        public async Task<string> SaveMemory(string content, string[]? tags = null, int importance = 1)
        {
            var (id, unreviewed) = await SaveNoteAsync(content, tags, importance);
            if (unreviewed) Log(SavedUnreviewed);
            return id;
        }

        /// <summary>Saves a memory or a shortcut, and says whether it was marked unreviewed.</summary>
        internal async Task<(string Id, bool Unreviewed)> SaveNoteAsync(string content, string[]? tags, int importance, bool shortcut = false, string? title = null)
        {
            using var saving = KliveAgentMemory.SavingFor(this);
            var entry = await agentService.Memory.SaveMemoryAsync(content, tags ?? Array.Empty<string>(), "agent", importance, shortcut ? "shortcut" : "general", title);
            agentService.Stats?.RecordMemoryActivity(saves: 1, recalls: 0);
            return (entry?.Id ?? string.Empty, entry != null && V2.V2Knowledge.IsUnreviewed(entry));
        }

        /// <summary>
        /// Save a shortcut — a reusable recipe you discovered for completing a type of task.
        /// Use this immediately after figuring out how to do something non-obvious (e.g. sending a Discord message
        /// to a guild by name). Shortcuts are shown at the top of every prompt so you can skip re-discovery.
        /// title: short label, e.g. "Send Discord message to guild by name"
        /// content: the exact script steps to follow next time (concise, step-by-step).
        /// Returns the memory id of the saved shortcut.
        /// </summary>
        public async Task<string> SaveShortcut(string title, string content, string[]? tags = null)
        {
            var (id, unreviewed) = await SaveNoteAsync(content, tags, 5, shortcut: true, title);
            if (unreviewed) Log(SavedUnreviewed);
            return id;
        }

        /// <summary>List all saved shortcuts.</summary>
        public async Task<string> GetShortcuts()
        {
            var shortcuts = await agentService.Memory.GetShortcutsAsync();
            if (shortcuts.Count == 0) return "No shortcuts saved yet.";
            var sb = new StringBuilder();
            foreach (var sc in shortcuts)
                sb.AppendLine($"[{sc.Title ?? "Untitled"} · saved {Data_Handling.TemporalFormat.StampWithAge(sc.CreatedAt)}] {sc.Content}");
            return sb.ToString();
        }

        /// <summary>Search persistent memories. Searches both content and tags as text — passing a tag name works.
        /// Optional since/until narrow the search to a time window: a UTC date-time ("2026-07-01") or a
        /// lookback duration ("7d", "24h") meaning that long ago.</summary>
        public async Task<List<AgentMemoryEntry>> RecallMemories(string query, int maxResults = 10, string? since = null, string? until = null)
        {
            agentService.Stats?.RecordMemoryActivity(saves: 0, recalls: 1);
            var now = DateTime.UtcNow;
            DateTime? sinceUtc = Data_Handling.TemporalParse.TryParsePastInstant(since, now, out var s) ? s : null;
            DateTime? untilUtc = Data_Handling.TemporalParse.TryParsePastInstant(until, now, out var u) ? u : null;
            return await agentService.Memory.RecallMemoriesAsync(query, maxResults, sinceUtc, untilUtc);
        }

        /// <summary>
        /// PROSPECTIVE MEMORY: schedule your future self to act. At dueAt ("in 2h30m", "45m", or a UTC
        /// date-time like "2026-07-15 09:00") a FULL agent turn fires with your instruction and every
        /// tool available; the outcome is reported to Klives. Optional repeatEvery ("1d", "2h") makes it
        /// recurring. Survives restarts (a missed task fires late with an explicit lateness note).
        /// A recurring task can end by itself: endsAt (same forms as dueAt) and/or maxFires.
        /// Use this — not a promise in prose — whenever work must happen at a later time.
        /// </summary>
        public async Task<string> ScheduleTask(string instruction, string dueAt, string? repeatEvery = null, string? endsAt = null, int? maxFires = null)
        {
            if (agentService.Scheduler == null) return "Scheduler unavailable.";
            return await agentService.Scheduler.ScheduleAsync(Authority?.TaskGrant(HasReadOutside) ?? V2.ActionKinds.None, klivesWroteIt: false,
                instruction, dueAt, repeatEvery, ConversationId, endsAtText: endsAt, maxFires: maxFires);
        }

        /// <summary>List active scheduled tasks (with due times and ages) plus recent completed/cancelled ones.</summary>
        public string ListScheduledTasks() => agentService.Scheduler?.Describe() ?? "Scheduler unavailable.";

        /// <summary>Cancel an active scheduled task by its id (or short-id prefix from ListScheduledTasks).</summary>
        public async Task<string> CancelScheduledTask(string idOrPrefix)
        {
            if (agentService.Scheduler == null) return "Scheduler unavailable.";
            return await agentService.Scheduler.CancelAsync(idOrPrefix);
        }

        /// <summary>Return all memories whose Tags collection contains the given tag (case-insensitive). Use this for exact tag filtering instead of RecallMemories.</summary>
        public async Task<List<AgentMemoryEntry>> RecallMemoriesByTag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return new List<AgentMemoryEntry>();
            agentService.Stats?.RecordMemoryActivity(saves: 0, recalls: 1);
            var all = await agentService.Memory.GetAllMemoriesAsync();
            return all.Where(m => m.Tags != null && m.Tags.Any(t => string.Equals(t, tag, StringComparison.OrdinalIgnoreCase))).ToList();
        }

        /// <summary>Return today's KliveAgent run-time stats (script counts, failure rate, token totals). Sourced directly from KliveAgentStats.</summary>
        /// <summary>
        /// FLAT, typed run-stats snapshot — every field is a scalar, so it serializes at any JSON depth
        /// (no cycle / depth errors) and can be dot-accessed directly. PREFER this over GetAgentStats()
        /// for script success rate, totals, and cost.
        /// Example: var s = GetAgentStatsSummary(); Log($"{s.LifetimeScriptSuccessRatePct}% over {s.LifetimeScriptsRun} scripts");
        /// </summary>
        public AgentStatsSummary? GetAgentStatsSummary()
        {
            return agentService.Stats?.BuildFlatSummary();
        }

        /// <summary>
        /// FLAT breakdown of your own script FAILURES: totals, compile-vs-runtime split, and the top error
        /// codes (e.g. CS1061, Runtime:JsonException) with counts. Scalars + a shallow list — serializes
        /// cleanly at any depth. Use this to see WHAT keeps failing without parsing GetRecentErrors.
        /// Example: var b = GetScriptFailureBreakdown(); foreach (var e in b.TopErrorCodes) Log($"{e.Code}: {e.Count}");
        /// </summary>
        public AgentScriptFailureBreakdown? GetScriptFailureBreakdown()
        {
            return agentService.Stats?.BuildScriptFailureBreakdown();
        }

        /// <summary>
        /// Rich, NESTED run-stats object (lifetime + today + daily/weekly/monthly history + top capabilities).
        /// Note: the deep shape can trip System.Text.Json depth limits — for a quick, safely-serializable
        /// view prefer GetAgentStatsSummary().
        /// </summary>
        public object GetAgentStats()
        {
            var s = agentService.Stats;
            if (s == null) return new { error = "Stats not initialised yet." };
            var todayKey = DateTime.UtcNow.ToString("yyyy-MM-dd");
            long lifetimeScripts = s.TotalScriptsRun;
            long lifetimeFailures = s.TotalScriptFailures;
            double lifetimeRate = lifetimeScripts > 0 ? Math.Round((double)lifetimeFailures / lifetimeScripts * 100.0, 1) : 0.0;
            // Today bucket lives inside KliveAgentStats; surface via the public summary.
            var summary = s.GetSummary();
            return new
            {
                todayUtcDate = todayKey,
                lifetimeScriptsRun = lifetimeScripts,
                lifetimeScriptFailures = lifetimeFailures,
                lifetimeScriptFailureRatePct = lifetimeRate,
                fullSummary = summary
            };
        }

        /// <summary>Forget a memory by its id (or short-id prefix as shown in prompts, e.g. "a3f1b2c4").
        /// Returns true if a memory was removed. Use this to curate memory: prune outdated beliefs,
        /// duplicates, and noise so future prompts stay clean.</summary>
        public async Task<bool> DeleteMemory(string idOrShortId)
        {
            var resolved = await agentService.Memory.ResolveIdAsync(idOrShortId);
            if (resolved == null) return false;
            return await agentService.Memory.DeleteMemoryAsync(resolved);
        }

        // ── Background Tasks ──

        /// <summary>
        /// Get the most recent error log entries from OmniLogging, newest last. Returns formatted lines:
        /// "yyyy-MM-dd HH:mm:ss UTC [ServiceName] message". Use this BEFORE reaching for reflection on logger internals.
        /// </summary>
        public List<string> GetRecentErrors(int limit = 20)
        {
            var result = new List<string>();
            var services = agentService.GetActiveServices();
            var logger = services.FirstOrDefault(s => s.GetType().Name == "OmniLogging" || s.GetName() == "OmniLogging");
            if (logger == null) return result;

            var queueField = logger.GetType().GetField("overallMessages",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (queueField == null) return result;
            var queue = queueField.GetValue(logger) as System.Collections.IEnumerable;
            if (queue == null) return result;

            var snapshot = new List<object>();
            foreach (var item in queue) snapshot.Add(item);

            foreach (var entry in snapshot)
            {
                var t = entry.GetType();
                var typeVal = t.GetField("type")?.GetValue(entry)?.ToString();
                if (typeVal != "Error") continue;
                var when = t.GetField("TimeOfLog")?.GetValue(entry) as DateTime? ?? DateTime.MinValue;
                var svc = t.GetField("serviceName")?.GetValue(entry)?.ToString() ?? "?";
                var msg = t.GetField("message")?.GetValue(entry)?.ToString() ?? "";
                if (msg.Length > 240) msg = msg.Substring(0, 240) + "…";
                // Logged in server-local time; shown in UTC like every other time the agent reads.
                result.Add($"{TemporalFormat.Stamp(when)} [{svc}] {msg}");
            }

            if (limit > 0 && result.Count > limit)
                result = result.GetRange(result.Count - limit, limit);
            return result;
        }

        /// <summary>Spawn a long-running background task with its own script.</summary>
        public string SpawnBackgroundTask(string description, string code)
        {
            return agentService.BackgroundTasks.SpawnTask(description, code, Authority, HasReadOutside, SavesUnreviewed);
        }

        // ── Utilities ──

        /// <summary>Safe async delay that respects cancellation.</summary>
        public async Task Delay(int milliseconds)
        {
            await Task.Delay(milliseconds, CancellationToken);
        }

        // Computer control (driving the real Windows desktop + browser) is intentionally NOT exposed here.
        // It is available ONLY as native LLM tools (computer_screenshot, computer_click, computer_type, …) so
        // the model invokes it directly — not by writing C# — and so each perception step's screenshot is fed
        // back to the vision model. Keeping it out of ScriptGlobals removes the dual-path confusion.

        // ── Codebase Reading ──

        private static readonly string CodebaseRoot = ResolveCodebaseRoot();

        /// <summary>The source tree the codebase tools read (native grep and find_files search it too).</summary>
        internal static string CodebaseRootPath => CodebaseRoot;

        private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".csproj", ".sln", ".json", ".xml", ".config", ".txt", ".md",
            ".yaml", ".yml", ".props", ".targets", ".razor", ".cshtml",
            ".dockerfile", ".py", ".sh", ".bash", ".ps1", ".js", ".mjs", ".cjs",
            ".ts", ".tsx", ".jsx", ".html", ".css", ".scss", ".sql", ".toml",
            ".ini", ".env", ".gitignore", ".editorconfig"
        };
        internal static bool IsAllowedSourceFile(string path)
        {
            string name = Path.GetFileName(path);
            return AllowedExtensions.Contains(Path.GetExtension(path))
                || name.Equals("Dockerfile", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Dockerfile.", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Makefile", StringComparison.OrdinalIgnoreCase);
        }
        private static readonly Regex NamespaceRegex = new(@"^\s*namespace\s+([A-Za-z0-9_.]+)", RegexOptions.Compiled);
        private static readonly Regex TypeDeclarationRegex = new(@"^\s*(?:public|internal|protected|private)?\s*(?:(?:abstract|sealed|static|partial|readonly|unsafe)\s+)*(class|interface|struct|record|enum)\s+([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.Compiled);
        private static readonly object ProjectClassIndexLock = new();
        private static List<ProjectClassInfo>? projectClassIndexCache;

        private string? ResolvePath(string relativePath)
        {
            var full = Path.GetFullPath(Path.Combine(CodebaseRoot, relativePath));
            if (!full.StartsWith(Path.GetFullPath(CodebaseRoot), StringComparison.OrdinalIgnoreCase))
                return null; // prevent directory traversal
            return full;
        }

        /// <summary>
        /// Resolve a runtime DATA path constant to an absolute path — no more reflecting through
        /// OmniPaths.GlobalPaths by hand. `key` is a GlobalPaths field name (e.g. "MemeScraperReelsDataDirectory").
        /// Returns the absolute path under the app base directory, or a "Did you mean" suggestion on a typo.
        /// Example: var dir = GetGlobalPath("MemeScraperReelsDataDirectory");
        /// </summary>
        public string GetGlobalPath(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return "Error: key is required.";

            var keys = GlobalPathKeys();
            string? token = FindGlobalPath(keys, key);
            if (token == null)
                return $"Unknown global path key '{key}'.{SuggestClosest(key, keys.Keys)}";
            return Omnipotent.Data_Handling.OmniPaths.GetPath(token);
        }

        /// <summary>Every GlobalPaths key and its current value: static string fields plus static string
        /// properties (Demiurge's paths are properties so they can follow its data root).</summary>
        private static Dictionary<string, Func<string?>> GlobalPathKeys()
        {
            var gpType = typeof(Omnipotent.Data_Handling.OmniPaths.GlobalPaths);
            var keys = new Dictionary<string, Func<string?>>(StringComparer.Ordinal);
            foreach (var f in gpType.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(string)))
                keys[f.Name] = () => f.GetValue(null) as string;
            foreach (var p in gpType.GetProperties(BindingFlags.Public | BindingFlags.Static).Where(p => p.PropertyType == typeof(string)))
                keys[p.Name] = () => p.GetValue(null) as string;
            return keys;
        }

        /// <summary>A GlobalPaths key's path (relative to the app folder), or null when no key has that
        /// name. Used by the native data-file tools.</summary>
        internal static string? ResolveGlobalPathKey(string key) =>
            string.IsNullOrWhiteSpace(key) ? null : FindGlobalPath(GlobalPathKeys(), key);

        /// <summary>Exact, then case-insensitive. Keys from before Projects became Demiurge
        /// ("ProjectsVolumesDirectory") still resolve, so remembered scripts keep working.</summary>
        private static string? FindGlobalPath(Dictionary<string, Func<string?>> keys, string key)
        {
            string trimmed = key.Trim();
            foreach (string candidate in new[] { trimmed, DemiurgeKeyFor(trimmed) })
            {
                if (keys.TryGetValue(candidate, out var exact)) return exact() ?? string.Empty;
                var loose = keys.Keys.FirstOrDefault(k => k.Equals(candidate, StringComparison.OrdinalIgnoreCase));
                if (loose != null) return keys[loose]() ?? string.Empty;
            }
            return null;
        }

        private static string DemiurgeKeyFor(string key) =>
            key.StartsWith("Projects", StringComparison.OrdinalIgnoreCase) ? "Demiurge" + key["Projects".Length..] : key;

        /// <summary>List files and folders in a codebase directory. Path is relative to the project root (e.g. "Omnipotent/Services").</summary>
        public string ListDirectory(string relativePath = "")
        {
            var dir = ResolvePath(relativePath);
            if (dir == null) return "Invalid path.";
            if (!Directory.Exists(dir)) return $"Directory not found: {relativePath}";

            var sb = new StringBuilder();
            sb.AppendLine($"Contents of {relativePath}/:");

            foreach (var d in Directory.GetDirectories(dir).OrderBy(d => d))
                sb.AppendLine($"  [DIR]  {Path.GetFileName(d)}/");

            foreach (var f in Directory.GetFiles(dir).OrderBy(f => f))
            {
                var ext = Path.GetExtension(f);
                if (IsAllowedSourceFile(f))
                {
                    var size = new FileInfo(f).Length;
                    sb.AppendLine($"  [FILE] {Path.GetFileName(f)} ({size:N0} bytes)");
                }
            }

            return sb.ToString();
        }

        /// <summary>Resolve a data path that may be a GlobalPaths KEY (e.g. "MemeScraperReelsDataDirectory")
        /// or a base-directory-relative / absolute path. Used by ListDataDirectory.</summary>
        private static string ResolveDataPath(string pathOrKey)
        {
            if (string.IsNullOrWhiteSpace(pathOrKey)) return AppDomain.CurrentDomain.BaseDirectory;

            string? token = FindGlobalPath(GlobalPathKeys(), pathOrKey);
            if (token != null)
                return Omnipotent.Data_Handling.OmniPaths.GetPath(token);

            return Path.IsPathRooted(pathOrKey)
                ? pathOrKey
                : Path.Combine(AppDomain.CurrentDomain.BaseDirectory, pathOrKey);
        }

        /// <summary>
        /// STRUCTURED listing of a runtime DATA directory (what ListDirectory — codebase-only — can't reach).
        /// `pathOrKey` is a GlobalPaths key (e.g. "MemeScraperReelsDataDirectory") OR a base-relative/absolute path.
        /// Returns a List&lt;AgentFileEntry&gt; (Name, FullPath, IsDirectory, SizeBytes, LastModifiedUtc) to LINQ over
        /// inline — e.g. pick a random file. Returns the FULL list (dirs can hold tens of thousands of files), so
        /// index/LINQ it; do NOT Log() the whole thing.
        /// Example: var reels = ListDataDirectory("MemeScraperReelsDataDirectory", "*.json"); var pick = reels[new Random().Next(reels.Count)];
        /// </summary>
        public List<AgentFileEntry> ListDataDirectory(string pathOrKey, string pattern = "*", bool recursive = false)
        {
            var result = new List<AgentFileEntry>();
            var dir = ResolveDataPath(pathOrKey);
            if (!Directory.Exists(dir)) return result;

            var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            foreach (var path in Directory.GetFileSystemEntries(dir, string.IsNullOrWhiteSpace(pattern) ? "*" : pattern, option))
            {
                bool isDir = Directory.Exists(path);
                long size = 0;
                DateTime mtime;
                try
                {
                    if (isDir) mtime = Directory.GetLastWriteTimeUtc(path);
                    else { var fi = new FileInfo(path); size = fi.Length; mtime = fi.LastWriteTimeUtc; }
                }
                catch { mtime = DateTime.MinValue; }

                result.Add(new AgentFileEntry
                {
                    Name = Path.GetFileName(path),
                    FullPath = path,
                    IsDirectory = isDir,
                    SizeBytes = size,
                    LastModifiedUtc = mtime
                });
            }
            return result;
        }

        /// <summary>Read a source file from the codebase. Path is relative to project root (e.g. "Omnipotent/Services/KliveAgent/KliveAgent.cs").
        /// Returns up to maxLines lines starting from startLine (1-based). Use startLine/maxLines to page through large files.</summary>
        public string ReadFile(string relativePath, int startLine = 1, int maxLines = 200)
        {
            var file = ResolvePath(relativePath);
            if (file == null) return "Invalid path.";
            if (!File.Exists(file)) return $"File not found: {relativePath}";

            var ext = Path.GetExtension(file);
            if (!IsAllowedSourceFile(file))
                return $"Cannot read source file '{Path.GetFileName(file)}' (extension '{ext}'). Allowed: {string.Join(", ", AllowedExtensions)}, Dockerfile, Makefile";

            var lines = File.ReadAllLines(file);
            var totalLines = lines.Length;
            startLine = Math.Max(1, startLine);
            var endLine = Math.Min(totalLines, startLine + maxLines - 1);
            // Verbatim: comment, blank and '*'-prefixed lines used to be dropped here, which hid markdown
            // bullets and every XML doc comment without saying so.
            var visibleEndLine = Math.Max(endLine, startLine - 1);

            var sb = new StringBuilder();
            sb.AppendLine($"File: {relativePath} (lines {startLine}-{visibleEndLine} of {totalLines})");
            for (int i = startLine - 1; i < endLine; i++)
                sb.AppendLine($"{i + 1,5} | {lines[i]}");

            if (visibleEndLine < totalLines)
                sb.AppendLine($"... {totalLines - visibleEndLine} more lines. Use ReadFile(\"{relativePath}\", startLine: {visibleEndLine + 1}) to continue.");

            return sb.ToString();
        }

        /// <summary>Search for a text pattern across all .cs files in the codebase. Returns matching file paths and line numbers with context.
        /// subfolder limits search scope (e.g. "Omnipotent/Services"). maxResults limits total matches.</summary>
        public string SearchCode(string searchText, string subfolder = "", int maxResults = 30)
            => SearchSource(searchText, subfolder, maxResults, literal: true);

        /// <summary>The native grep's search, for the script helpers: a pruned walk (no bin/obj/.claude/serverBuild/
        /// SavedData copies), a time budget and the run's token.</summary>
        private string SearchSource(string pattern, string subfolder, int maxResults, bool literal)
        {
            string? path = string.IsNullOrWhiteSpace(subfolder) ? null : subfolder.Replace('\\', '/');
            // A single source file need not be .cs; a folder means its .cs files.
            string? glob = path != null && ResolvePath(path) is { } file && File.Exists(file) ? Path.GetFileName(file) : null;
            return KliveAgentCodeSearch.Grep(CodebaseRoot,
                new KliveAgentCodeSearch.GrepOptions(pattern, Path: path, Glob: glob, IgnoreCase: literal, FixedString: literal, MaxResults: maxResults),
                KliveAgentCodeSearch.DefaultBudget, CancellationToken);
        }

        /// <summary>Find all files matching a filename pattern (e.g. "*.cs", "KliveBot*"). subfolder limits scope.</summary>
        public string FindFiles(string pattern, string subfolder = "", int maxResults = 50)
        {
            var dir = ResolvePath(subfolder);
            if (dir == null || !Directory.Exists(dir)) return $"Directory not found: {subfolder}";

            var files = Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories)
                .Take(maxResults)
                .Select(f => Path.GetRelativePath(CodebaseRoot, f).Replace('\\', '/'))
                .ToList();

            if (files.Count == 0) return $"No files matching '{pattern}' in {(string.IsNullOrEmpty(subfolder) ? "codebase" : subfolder)}.";
            var sb = new StringBuilder();
            sb.AppendLine($"Found {files.Count} file(s) matching '{pattern}':");
            foreach (var f in files) sb.AppendLine($"  {f}");
            if (files.Count >= maxResults) sb.AppendLine($"  ... (capped at {maxResults} results)");
            return sb.ToString();
        }

        /// <summary>List classes, records, structs, interfaces, and enums in the project source code with source paths and line numbers.</summary>
        public List<ProjectClassInfo> ListProjectClasses(string query = "", int maxResults = 500)
        {
            var classes = GetProjectClassIndex();
            IEnumerable<ProjectClassInfo> filtered = classes;

            if (!string.IsNullOrWhiteSpace(query))
            {
                filtered = filtered.Where(c =>
                    c.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    c.FullName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    c.Namespace.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    c.RelativePath.Contains(query, StringComparison.OrdinalIgnoreCase));
            }

            return filtered
                .OrderBy(c => c.FullName)
                .Take(Math.Max(1, maxResults))
                .ToList();
        }

        /// <summary>Find a project class/type by short or full name.</summary>
        public ProjectClassInfo? FindProjectClass(string typeName)
        {
            if (string.IsNullOrWhiteSpace(typeName)) return null;

            var classes = GetProjectClassIndex();
            // A short name several types share (KliveAgent's ScriptGlobals and the one nested in
            // Demiurge's StimulusScriptAdapter) means the top-level type, whichever folder sorts first.
            var byName = classes.Where(c => c.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase)).ToList();
            var named = byName.FirstOrDefault(c => typeof(ScriptGlobals).Assembly.GetType(c.FullName) != null)
                ?? byName.FirstOrDefault();
            return classes.FirstOrDefault(c => c.FullName.Equals(typeName, StringComparison.OrdinalIgnoreCase))
                ?? named
                ?? classes.FirstOrDefault(c => c.FullName.Contains(typeName, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Read source around a class/type declaration so you can inspect its implementation quickly.</summary>
        public string ExploreClassCode(string typeName, int maxLines = 220)
        {
            var classInfo = FindProjectClass(typeName);
            if (classInfo == null) return $"Type '{typeName}' not found in project source. Use ListProjectClasses() to browse available classes.";

            var startLine = Math.Max(1, classInfo.LineNumber - 20);
            return ReadFile(classInfo.RelativePath, startLine, maxLines);
        }

        /// <summary>Get structured documentation for all matching method overloads from project source comments and signatures.</summary>
        public List<ProjectMethodDocumentation> GetMethodDocumentationEntries(string typeName, string methodName)
        {
            var classInfo = FindProjectClass(typeName);
            if (classInfo == null) return new List<ProjectMethodDocumentation>();

            var file = ResolvePath(classInfo.RelativePath);
            if (file == null || !File.Exists(file)) return new List<ProjectMethodDocumentation>();

            try
            {
                var lines = File.ReadAllLines(file);
                var reflectedType = ResolveType(typeName) ?? ResolveType(classInfo.FullName);
                return FindMethodDocumentationEntries(lines, classInfo, methodName, reflectedType);
            }
            catch
            {
                return new List<ProjectMethodDocumentation>();
            }
        }

        /// <summary>Get readable documentation for a method including signature, summary, parameters, and returns information.</summary>
        public string GetMethodDocumentation(string typeName, string methodName)
        {
            var docs = GetMethodDocumentationEntries(typeName, methodName);
            if (docs.Count == 0)
                return $"No method documentation found for {typeName}.{methodName}. Try GetTypeSchema(\"{typeName}\") or ExploreClassCode(\"{typeName}\").";

            var sb = new StringBuilder();
            foreach (var doc in docs)
            {
                sb.AppendLine(doc.Signature);
                sb.AppendLine($"  Source: {doc.RelativePath}:{doc.LineNumber}");
                if (!string.IsNullOrWhiteSpace(doc.Summary))
                    sb.AppendLine($"  Summary: {doc.Summary}");

                if (doc.Parameters.Count > 0)
                {
                    sb.AppendLine("  Parameters:");
                    foreach (var parameter in doc.Parameters)
                    {
                        var defaultText = parameter.HasDefaultValue ? $" = {parameter.DefaultValue ?? "null"}" : string.Empty;
                        var documentation = string.IsNullOrWhiteSpace(parameter.Documentation) ? string.Empty : $" - {parameter.Documentation}";
                        sb.AppendLine($"    {parameter.Type} {parameter.Name}{defaultText}{documentation}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(doc.Returns))
                    sb.AppendLine($"  Returns: {doc.Returns}");

                sb.AppendLine("---");
            }

            return sb.ToString().TrimEnd('-', '\r', '\n');
        }

        // ── Spec Ch.3/4/6/7 — Codebase Index & Graph Discovery Tools ──

        /// <summary>Returns the file path and line number where a type or method is defined.</summary>
        public string FindDefinition(string symbolName)
        {
            if (agentService.CodebaseIndex == null) return "Codebase index not ready.";
            var defs = agentService.CodebaseIndex.FindDefinitions(symbolName);
            if (defs.Count == 0) return $"No definition found for '{symbolName}'.";
            var sb = new StringBuilder();
            foreach (var d in defs)
                sb.AppendLine($"{d.FilePath}:{d.LineNumber}  ({d.Kind}: {d.Name})");
            return sb.ToString().TrimEnd();
        }

        /// <summary>Returns all files that reference the given type name.</summary>
        public string FindReferences(string typeName)
        {
            if (agentService.CodebaseIndex == null) return "Codebase index not ready.";
            var files = agentService.CodebaseIndex.FindReferencingFiles(typeName);
            if (files.Count == 0) return $"No files reference '{typeName}'.";
            return string.Join("\n", files);
        }

        /// <summary>Lists all symbols declared in the given file (relative path from codebase root).</summary>
        public string GetFileSymbols(string relativePath)
        {
            if (agentService.CodebaseIndex == null) return "Codebase index not ready.";
            var symbols = agentService.CodebaseIndex.GetFileSymbols(relativePath);
            if (symbols.Count == 0) return $"No symbols found in '{relativePath}' (check path is relative to codebase root).";
            var sb = new StringBuilder();
            sb.AppendLine($"Symbols in {relativePath}:");
            foreach (var s in symbols)
            {
                var parent = string.IsNullOrEmpty(s.DeclaringType) ? "" : $" (in {s.DeclaringType})";
                sb.AppendLine($"  {s.Kind,-12} {s.Name}{parent}  line {s.LineNumber}");
            }
            return sb.ToString().TrimEnd();
        }

        /// <summary>Regex-based search across .cs source files. subfolder may be a directory or a single .cs file path.</summary>
        // One regex built up front with a per-match timeout. It used to swallow a bad pattern's error per file
        // and answer "No matches".
        public string SearchCodeRegex(string pattern, string subfolder = "", int maxResults = 30)
            => SearchSource(pattern, subfolder, maxResults, literal: false);

        /// <summary>BM25-ranked search across .cs source files (best relevance for natural-language queries).</summary>
        public string SearchCodeHybrid(string query, int maxResults = 25)
        {
            var root = ResolveCodebaseRoot();
            var queryTerms = query.ToLowerInvariant()
                .Split(new[] { ' ', '_', '.', '(', ')', ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 2).Distinct().ToList();
            if (queryTerms.Count == 0) return "Query too short.";

            // BM25 scoring at line level — k1=1.5, b=0.75. One pass lowercases each line once, counts each
            // term's document frequency and keeps only the lines that hold a term, so scoring is linear.
            const double k1 = 1.5, b = 0.75;
            var budget = KliveAgentCodeSearch.DefaultBudget;
            var timer = Stopwatch.StartNew();
            var df = queryTerms.ToDictionary(t => t, _ => 0);
            var candidates = new List<(string rel, int lineNo, string text, int[] tf)>();
            long totalLength = 0;
            int N = 0;
            bool outOfTime = false;
            try
            {
                foreach (var file in KliveAgentCodebaseIndex.EnumerateSourceFiles(root, CancellationToken))
                {
                    if (timer.Elapsed > budget) { outOfTime = true; break; }
                    string[] lines;
                    try
                    {
                        if (new FileInfo(file).Length > KliveAgentCodeSearch.MaxFileBytes) continue;
                        lines = File.ReadAllLines(file);
                    }
                    catch { continue; }

                    var rel = MakeRelative(root, file);
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (string.IsNullOrWhiteSpace(lines[i])) continue;
                        N++;
                        totalLength += lines[i].Length;
                        var lower = lines[i].ToLowerInvariant();
                        int[]? tf = null;
                        for (int t = 0; t < queryTerms.Count; t++)
                        {
                            int count = CountOccurrences(lower, queryTerms[t]);
                            if (count == 0) continue;
                            df[queryTerms[t]]++;
                            (tf ??= new int[queryTerms.Count])[t] = count;
                        }
                        if (tf != null) candidates.Add((rel, i + 1, lines[i], tf));
                    }
                }
            }
            catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
            {
                return "SearchCodeHybrid was stopped.";
            }

            double avgLen = N == 0 ? 1 : (double)totalLength / N;
            var idf = queryTerms.Select(t => Math.Log((N - df[t] + 0.5) / (df[t] + 0.5) + 1)).ToArray();

            var scored = new List<(double score, string rel, int lineNo, string text)>(candidates.Count);
            foreach (var (rel, lineNo, text, tf) in candidates)
            {
                double score = 0;
                for (int t = 0; t < tf.Length; t++)
                {
                    if (tf[t] == 0) continue;
                    score += idf[t] * (tf[t] * (k1 + 1)) / (tf[t] + k1 * (1 - b + b * text.Length / avgLen));
                }
                if (score > 0) scored.Add((score, rel, lineNo, text));
            }

            string tail = outOfTime
                ? $"\n[stopped after {budget.TotalSeconds:0}s: ranked over the files read so far]"
                : "";
            var top = scored.OrderByDescending(x => x.score).Take(maxResults).ToList();
            if (top.Count == 0) return $"No matches for '{query}'.{tail}";
            var sb = new StringBuilder();
            foreach (var (_, rel, lineNo, text) in top)
                sb.AppendLine($"{rel}:{lineNo}: {text.Trim()}");
            return sb.ToString().TrimEnd() + tail;
        }

        /// <summary>Returns the current token-budgeted repo map (personalised to the seed query if provided).</summary>
        public string GetRepoMap(int maxTokens = 4000)
        {
            if (agentService.RepoMap == null) return "Repo map not ready.";
            return agentService.RepoMap.GetRepoMap(maxTokens);
        }

        /// <summary>Returns the top N files ranked by structural PageRank (optionally seeded by a query string).</summary>
        public string GetRankedFiles(int max = 20, string seed = "")
        {
            if (agentService.SymbolGraph == null) return "Symbol graph not ready.";
            IEnumerable<string>? seeds = string.IsNullOrWhiteSpace(seed) ? null
                : agentService.CodebaseIndex?.FindDefinitions(seed).Select(d => d.FilePath);
            var ranked = agentService.SymbolGraph.GetRankedFiles(seeds, max);
            if (ranked.Count == 0) return "No ranked files available.";
            var sb = new StringBuilder();
            sb.AppendLine($"Top {ranked.Count} files by PageRank:");
            foreach (var (path, score) in ranked)
                sb.AppendLine($"  {score:F4}  {path}");
            return sb.ToString().TrimEnd();
        }

        // ── Internal helpers ──

        private static string MakeRelative(string root, string fullPath)
        {
            if (!root.EndsWith(Path.DirectorySeparatorChar))
                root += Path.DirectorySeparatorChar;
            return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                ? fullPath[root.Length..]
                : fullPath;
        }

        private static int CountOccurrences(string haystack, string needle)
        {
            if (string.IsNullOrEmpty(needle)) return 0;
            int count = 0, index = 0;
            while ((index = haystack.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
            { count++; index += needle.Length; }
            return count;
        }

        private static string ResolveCodebaseRoot()
        {
            var candidates = new List<string?>
            {
                AppDomain.CurrentDomain.BaseDirectory,
                Omnipotent.Data_Handling.OmniPaths.CodebaseDirectory,
            };

            foreach (var candidate in candidates)
            {
                var resolved = TryFindCodebaseRoot(candidate);
                if (resolved != null)
                    return resolved;
            }

            return Path.GetFullPath(Omnipotent.Data_Handling.OmniPaths.CodebaseDirectory);
        }

        private static string? TryFindCodebaseRoot(string? startPath)
        {
            if (string.IsNullOrWhiteSpace(startPath))
                return null;

            var current = new DirectoryInfo(Path.GetFullPath(startPath));
            if (!current.Exists)
                current = current.Parent;

            while (current != null)
            {
                var solutionFile = Path.Combine(current.FullName, "Omnipotent.sln");
                var projectFolder = Path.Combine(current.FullName, "Omnipotent");
                if (File.Exists(solutionFile) || Directory.Exists(projectFolder))
                    return current.FullName;

                current = current.Parent;
            }

            return null;
        }

        private static readonly string[] SourceIndexExcludedSegments =
            { "bin", "obj", "serverBuild", "SavedData", "ffmpeg-download", "work", ".git" };

        // Runtime-deployed trees (serverBuild, SavedData project volumes, build outputs, scratch dirs)
        // contain full copies of the source and would pollute the class index with duplicates
        // (and slow it to a crawl). They are not project source.
        private static bool IsSourceIndexFile(string path)
        {
            var normalized = "/" + path.Replace("\\", "/") + "/";
            foreach (var segment in SourceIndexExcludedSegments)
                if (normalized.Contains("/" + segment + "/", StringComparison.OrdinalIgnoreCase))
                    return false;
            return true;
        }

        private List<ProjectClassInfo> GetProjectClassIndex()
        {
            lock (ProjectClassIndexLock)
            {
                if (projectClassIndexCache != null)
                    return projectClassIndexCache;

                var classes = new List<ProjectClassInfo>();
                // Pruned walk: filtering paths after a plain recursive enumeration still visited every
                // file under SavedData and serverBuild, so the first GetMethodDocumentation /
                // FindProjectClass of a process could outlast the 30s script limit on the server.
                foreach (var file in KliveAgentCodebaseIndex.EnumerateSourceFiles(CodebaseRoot)
                    .Where(IsSourceIndexFile))
                {
                    try
                    {
                        classes.AddRange(ParseProjectClassesFromFile(file));
                    }
                    catch
                    {
                    }
                }

                projectClassIndexCache = classes
                    .OrderBy(c => c.FullName, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(c => c.LineNumber)
                    .ToList();

                return projectClassIndexCache;
            }
        }

        private List<ProjectClassInfo> ParseProjectClassesFromFile(string filePath)
        {
            var lines = File.ReadAllLines(filePath);
            var relativePath = Path.GetRelativePath(CodebaseRoot, filePath).Replace('\\', '/');
            var results = new List<ProjectClassInfo>();
            var currentNamespace = string.Empty;
            var pendingXml = new List<string>();

            for (int i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith("///", StringComparison.Ordinal))
                {
                    pendingXml.Add(trimmed[3..].Trim());
                    continue;
                }

                var namespaceMatch = NamespaceRegex.Match(trimmed);
                if (namespaceMatch.Success)
                {
                    currentNamespace = namespaceMatch.Groups[1].Value.Trim();
                    continue;
                }

                var typeMatch = TypeDeclarationRegex.Match(trimmed);
                if (typeMatch.Success)
                {
                    var kind = typeMatch.Groups[1].Value;
                    var name = typeMatch.Groups[2].Value;
                    var summary = ParseDocumentationComment(pendingXml).Summary;
                    var fullName = string.IsNullOrWhiteSpace(currentNamespace) ? name : $"{currentNamespace}.{name}";

                    results.Add(new ProjectClassInfo
                    {
                        Name = name,
                        FullName = fullName,
                        Namespace = currentNamespace,
                        RelativePath = relativePath,
                        LineNumber = i + 1,
                        Kind = kind,
                        Summary = summary,
                    });

                    pendingXml.Clear();
                    continue;
                }

                if (trimmed.StartsWith("[", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(trimmed))
                    continue;

                pendingXml.Clear();
            }

            return results;
        }

        private List<ProjectMethodDocumentation> FindMethodDocumentationEntries(string[] lines, ProjectClassInfo classInfo, string methodName, Type? reflectedType)
        {
            var results = new List<ProjectMethodDocumentation>();
            var pendingXml = new List<string>();
            var declarationRegex = new Regex($@"^\s*(?:(?:\[[^\]]+\]\s*)*)(?:(?:public|private|protected|internal|static|virtual|override|abstract|sealed|partial|async|extern|unsafe|new)\s+)+[^=;]*\b{Regex.Escape(methodName)}\s*\(", RegexOptions.Compiled);

            for (int i = 0; i < lines.Length; i++)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.StartsWith("///", StringComparison.Ordinal))
                {
                    pendingXml.Add(trimmed[3..].Trim());
                    continue;
                }

                if (declarationRegex.IsMatch(trimmed))
                {
                    var signatureLines = new List<string>();
                    var cursor = i;
                    var parenDepth = 0;
                    do
                    {
                        var current = lines[cursor].Trim();
                        signatureLines.Add(current);
                        parenDepth += current.Count(ch => ch == '(');
                        parenDepth -= current.Count(ch => ch == ')');
                        cursor++;
                    }
                    while (cursor < lines.Length && (parenDepth > 0 || !LooksLikeDeclarationTerminator(signatureLines[^1])) && signatureLines.Count < 20);

                    var signature = NormalizeSignature(signatureLines);
                    var methodDocs = ParseDocumentationComment(pendingXml);
                    var documentedParameters = BuildParameterDocumentation(signature, methodDocs.ParamDocs, reflectedType, methodName);

                    results.Add(new ProjectMethodDocumentation
                    {
                        TypeName = classInfo.FullName,
                        MethodName = methodName,
                        Signature = signature,
                        Summary = methodDocs.Summary,
                        Returns = methodDocs.Returns,
                        RelativePath = classInfo.RelativePath,
                        LineNumber = i + 1,
                        Parameters = documentedParameters,
                    });

                    pendingXml.Clear();
                    i = Math.Max(i, cursor - 1);
                    continue;
                }

                if (trimmed.StartsWith("[", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(trimmed))
                    continue;

                pendingXml.Clear();
            }

            if (results.Count == 0 && reflectedType != null)
            {
                foreach (var method in reflectedType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                    .Where(m => m.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase)))
                {
                    results.Add(new ProjectMethodDocumentation
                    {
                        TypeName = reflectedType.FullName ?? reflectedType.Name,
                        MethodName = method.Name,
                        Signature = BuildReflectionSignature(method),
                        RelativePath = classInfo.RelativePath,
                        LineNumber = classInfo.LineNumber,
                        Parameters = method.GetParameters().Select(p => new ProjectParameterDocumentation
                        {
                            Name = p.Name ?? string.Empty,
                            Type = SimplifyTypeName(p.ParameterType),
                            HasDefaultValue = p.HasDefaultValue,
                            DefaultValue = p.HasDefaultValue ? (p.DefaultValue?.ToString() ?? "null") : null,
                        }).ToList(),
                    });
                }
            }

            return results;
        }

        private List<ProjectParameterDocumentation> BuildParameterDocumentation(string signature, Dictionary<string, string> paramDocs, Type? reflectedType, string methodName)
        {
            var parametersFromSignature = ParseParametersFromSignature(signature);
            var reflectedCandidates = reflectedType?
                .GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                .Where(m => m.Name.Equals(methodName, StringComparison.OrdinalIgnoreCase) && m.GetParameters().Length == parametersFromSignature.Count)
                .ToList();

            var reflectedParameters = reflectedCandidates?.FirstOrDefault()?.GetParameters();

            for (int i = 0; i < parametersFromSignature.Count; i++)
            {
                var parameter = parametersFromSignature[i];
                parameter.Documentation = paramDocs.TryGetValue(parameter.Name, out var doc) ? doc : null;

                if (reflectedParameters != null && i < reflectedParameters.Length)
                {
                    parameter.Type = SimplifyTypeName(reflectedParameters[i].ParameterType);
                    parameter.HasDefaultValue = reflectedParameters[i].HasDefaultValue;
                    parameter.DefaultValue = reflectedParameters[i].HasDefaultValue ? (reflectedParameters[i].DefaultValue?.ToString() ?? "null") : null;
                }
            }

            return parametersFromSignature;
        }

        private List<ProjectParameterDocumentation> ParseParametersFromSignature(string signature)
        {
            var openParen = signature.IndexOf('(');
            var closeParen = signature.LastIndexOf(')');
            if (openParen < 0 || closeParen <= openParen)
                return new List<ProjectParameterDocumentation>();

            var parameterList = signature.Substring(openParen + 1, closeParen - openParen - 1);
            var segments = SplitTopLevel(parameterList);
            var results = new List<ProjectParameterDocumentation>();

            foreach (var rawSegment in segments)
            {
                var segment = rawSegment.Trim();
                if (string.IsNullOrWhiteSpace(segment))
                    continue;

                var withoutDefault = segment.Split('=')[0].Trim();
                withoutDefault = Regex.Replace(withoutDefault, @"\[[^\]]+\]\s*", string.Empty);
                var tokens = withoutDefault.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Where(t => t is not "ref" and not "out" and not "in" and not "params" and not "this")
                    .ToArray();

                if (tokens.Length == 0)
                    continue;

                var name = tokens[^1];
                var type = tokens.Length > 1 ? string.Join(" ", tokens.Take(tokens.Length - 1)) : "object";
                results.Add(new ProjectParameterDocumentation
                {
                    Name = name,
                    Type = type,
                });
            }

            return results;
        }

        private static List<string> SplitTopLevel(string value)
        {
            var result = new List<string>();
            if (string.IsNullOrWhiteSpace(value))
                return result;

            var current = new StringBuilder();
            var angleDepth = 0;
            var parenDepth = 0;
            var bracketDepth = 0;

            foreach (var ch in value)
            {
                switch (ch)
                {
                    case '<': angleDepth++; break;
                    case '>': angleDepth = Math.Max(0, angleDepth - 1); break;
                    case '(': parenDepth++; break;
                    case ')': parenDepth = Math.Max(0, parenDepth - 1); break;
                    case '[': bracketDepth++; break;
                    case ']': bracketDepth = Math.Max(0, bracketDepth - 1); break;
                    case ',':
                        if (angleDepth == 0 && parenDepth == 0 && bracketDepth == 0)
                        {
                            result.Add(current.ToString());
                            current.Clear();
                            continue;
                        }
                        break;
                }

                current.Append(ch);
            }

            if (current.Length > 0)
                result.Add(current.ToString());

            return result;
        }

        private static bool LooksLikeDeclarationTerminator(string line)
        {
            return line.Contains('{') || line.Contains("=>") || line.EndsWith(';');
        }

        private static string NormalizeSignature(IEnumerable<string> signatureLines)
        {
            return Regex.Replace(string.Join(" ", signatureLines).Trim(), @"\s+", " ");
        }

        private static string BuildReflectionSignature(MethodInfo method)
        {
            var access = method.IsPublic ? "public" : method.IsFamily ? "protected" : method.IsPrivate ? "private" : "internal";
            var staticText = method.IsStatic ? " static" : string.Empty;
            var parameters = string.Join(", ", method.GetParameters().Select(p =>
                $"{SimplifyTypeName(p.ParameterType)} {p.Name}" + (p.HasDefaultValue ? $" = {p.DefaultValue ?? "null"}" : string.Empty)));
            return $"{access}{staticText} {SimplifyTypeName(method.ReturnType)} {method.Name}({parameters})";
        }

        private (string? Summary, string? Returns, Dictionary<string, string> ParamDocs) ParseDocumentationComment(List<string> xmlLines)
        {
            if (xmlLines.Count == 0)
                return (null, null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

            try
            {
                var xml = $"<root>{string.Join(Environment.NewLine, xmlLines)}</root>";
                var root = XElement.Parse(xml);
                var paramDocs = root.Elements("param")
                    .Where(e => e.Attribute("name") != null)
                    .ToDictionary(
                        e => e.Attribute("name")!.Value,
                        e => NormalizeDocumentationText(e.Value) ?? string.Empty,
                        StringComparer.OrdinalIgnoreCase);

                return (
                    NormalizeDocumentationText(root.Element("summary")?.Value),
                    NormalizeDocumentationText(root.Element("returns")?.Value),
                    paramDocs);
            }
            catch
            {
                return (NormalizeDocumentationText(string.Join(" ", xmlLines)), null, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            }
        }

        private static string? NormalizeDocumentationText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            return Regex.Replace(value.Trim(), @"\s+", " ");
        }

        private Type? ResolveType(string typeName)
        {
            // First check active services by type name
            if (agentService != null)
            {
                var svc = agentService.GetActiveServices()
                    .FirstOrDefault(s => s.GetType().Name.Equals(typeName, StringComparison.OrdinalIgnoreCase));
                if (svc != null) return svc.GetType();
            }

            // Then search all loaded assemblies
            foreach (var asm in GetOmnipotentAssemblies())
            {
                var type = SafeGetTypes(asm).FirstOrDefault(t =>
                    t.Name.Equals(typeName, StringComparison.OrdinalIgnoreCase) ||
                    t.FullName?.Equals(typeName, StringComparison.OrdinalIgnoreCase) == true);
                if (type != null) return type;
            }

            return null;
        }

        private static IEnumerable<Assembly> GetOmnipotentAssemblies()
        {
            return AppDomain.CurrentDomain.GetAssemblies()
                .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location)
                    && a.FullName?.Contains("Omnipotent") == true);
        }

        private static Type[] SafeGetTypes(Assembly asm)
        {
            try
            {
                return asm.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                return ex.Types.OfType<Type>().ToArray();
            }
            catch
            {
                return Array.Empty<Type>();
            }
        }

        // ── "Did you mean" suggestions for not-found members/methods ──
        // Turns a wasted "guess → wrong → retry" round-trip into a fix that lands in the same retry.

        /// <summary>Up to <paramref name="max"/> candidate names closest to <paramref name="target"/>
        /// (case-insensitive substring preferred, else Levenshtein ratio ≥ 0.5).</summary>
        private static List<string> ClosestNames(string target, IEnumerable<string> candidates, int max = 3)
        {
            if (string.IsNullOrWhiteSpace(target) || candidates == null) return new List<string>();
            var lt = target.ToLowerInvariant();
            return candidates.Where(c => !string.IsNullOrEmpty(c)).Distinct()
                .Select(c => new { c, score = NameSimilarity(lt, c.ToLowerInvariant()) })
                .Where(x => x.score > 0)
                .OrderByDescending(x => x.score)
                .Take(max)
                .Select(x => x.c)
                .ToList();
        }

        private static double NameSimilarity(string a, string b)
        {
            if (a.Length == 0 || b.Length == 0) return 0;
            if (a == b) return 100;
            if (b.Contains(a) || a.Contains(b)) return 10.0 + 1.0 / (1 + Math.Abs(a.Length - b.Length));
            int max = Math.Max(a.Length, b.Length);
            double ratio = 1.0 - (double)Levenshtein(a, b) / max;
            return ratio >= 0.5 ? ratio : 0; // only suggest reasonably-close names
        }

        private static int Levenshtein(string s, string t)
        {
            var d = new int[s.Length + 1, t.Length + 1];
            for (int i = 0; i <= s.Length; i++) d[i, 0] = i;
            for (int j = 0; j <= t.Length; j++) d[0, j] = j;
            for (int i = 1; i <= s.Length; i++)
                for (int j = 1; j <= t.Length; j++)
                {
                    int cost = s[i - 1] == t[j - 1] ? 0 : 1;
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + cost);
                }
            return d[s.Length, t.Length];
        }

        /// <summary>" Did you mean: a, b?" or "" if nothing is close. For member names.</summary>
        private static string SuggestClosest(string target, IEnumerable<string> candidates, int max = 3)
        {
            var c = ClosestNames(target, candidates, max);
            return c.Count == 0 ? string.Empty : $" Did you mean: {string.Join(", ", c)}?";
        }

        /// <summary>All field + property names across the inheritance chain, for member suggestions.</summary>
        private static IEnumerable<string> CollectMemberNames(Type type)
        {
            var names = new List<string>();
            var t = type;
            while (t != null && t != typeof(object))
            {
                names.AddRange(t.GetFields(DeepFlags).Where(f => !f.Name.StartsWith("<")).Select(f => f.Name));
                names.AddRange(t.GetProperties(DeepFlags).Where(p => p.GetIndexParameters().Length == 0).Select(p => p.Name));
                t = t.BaseType;
            }
            return names.Distinct();
        }

        /// <summary>" Did you mean: sig1 | sig2?" — closest methods rendered as full signatures, so the
        /// right overload is visible in the retry the agent is already writing.</summary>
        private static string SuggestClosestMethods(string target, Type type, int max = 3)
        {
            var methods = type.GetMethods(DeepFlags).Where(m => !m.IsSpecialName && m.DeclaringType != typeof(object)).ToList();
            var bestNames = ClosestNames(target, methods.Select(m => m.Name), max);
            if (bestNames.Count == 0) return string.Empty;
            var sigs = methods.Where(m => bestNames.Contains(m.Name))
                .Select(m => $"{m.Name}({string.Join(", ", m.GetParameters().Select(p => SimplifyTypeName(p.ParameterType) + " " + p.Name))}) -> {SimplifyTypeName(m.ReturnType)}")
                .Distinct().Take(5);
            return $" Did you mean: {string.Join(" | ", sigs)}?";
        }

        private static MethodInfo? ResolveMethod(Type target, string name, BindingFlags flags, object[] args)
        {
            var candidates = target.GetMethods(flags).Where(m => m.Name == name && m.GetParameters().Length == args.Length);
            foreach (var m in candidates)
            {
                var ps = m.GetParameters();
                bool ok = true;
                for (int i = 0; i < ps.Length; i++)
                {
                    var pType = ps[i].ParameterType;
                    var a = args[i];
                    if (a == null)
                    {
                        if (pType.IsValueType && Nullable.GetUnderlyingType(pType) == null) { ok = false; break; }
                    }
                    else
                    {
                        if (!pType.IsAssignableFrom(a.GetType())) { ok = false; break; }
                    }
                }
                if (ok) return m;
            }
            return null;
        }

        private static string SimplifyTypeName(Type type)
        {
            if (type == typeof(void)) return "void";
            if (type == typeof(string)) return "string";
            if (type == typeof(int)) return "int";
            if (type == typeof(bool)) return "bool";
            if (type == typeof(double)) return "double";
            if (type == typeof(float)) return "float";
            if (type == typeof(long)) return "long";
            if (type == typeof(object)) return "object";
            if (type == typeof(Task)) return "Task";
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Task<>))
                return $"Task<{SimplifyTypeName(type.GetGenericArguments()[0])}>";
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
                return $"List<{SimplifyTypeName(type.GetGenericArguments()[0])}>";
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                var args = type.GetGenericArguments();
                return $"Dictionary<{SimplifyTypeName(args[0])}, {SimplifyTypeName(args[1])}>";
            }
            return type.Name;
        }
    }
}
