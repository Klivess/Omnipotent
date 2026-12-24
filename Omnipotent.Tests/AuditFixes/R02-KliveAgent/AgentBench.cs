using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Data_Handling;
using Omnipotent.Logging;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveAgent.V2;
using Omnipotent.Services.KliveBot_Discord;
using Omnipotent.Services.KliveLLM;
using AgentService = Omnipotent.Services.KliveAgent.KliveAgent;
using LlmService = Omnipotent.Services.KliveLLM.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.R02KliveAgent;

/// <summary>
/// The real KliveAgent (run records, both engines, tool dispatch, scheduler) over a scripted model provider, with real
/// settings in a temporary folder and none of the services that would start anything.
/// </summary>
internal sealed class AgentBench : IDisposable
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private readonly string folder = Directory.CreateTempSubdirectory("agent-bench-").FullName;
    private readonly OmniSettingsProtector protector = new(RandomNumberGenerator.GetBytes(32));

    public readonly AgentService Agent = new() { serviceID = "agent" };
    public readonly OmniServiceManager Manager = (OmniServiceManager)RuntimeHelpers.GetUninitializedObject(typeof(OmniServiceManager));
    public readonly Provider Model = new();
    private readonly OmniGlobalSettingsManager settings;

    public string File(string name) => Path.Combine(folder, name);

    private HashSet<string> memoriesBefore = new();

    private AgentBench() => settings = new OmniGlobalSettingsManager(Path.Combine(folder, "settings"), protector) { serviceID = "settings" };

    public static async Task<AgentBench> StartAsync(string engine)
    {
        var bench = new AgentBench();
        var agent = bench.Agent;
        var logger = new OmniLogging();
        Active(logger);
        Set(typeof(OmniServiceManager), bench.Manager, "logger", logger);
        var files = new DataUtil();
        files.ReplaceDataManager(bench.Manager);
        bench.Manager.fileHandlerService = files;
        files.ServiceStart();

        await bench.settings.InitializeAsync();
        Active(bench.settings);
        var llm = new LlmService(new HttpClient(bench.Model))
        {
            serviceID = "llm",
            Routing = LlmRoutingStore.InMemory(new LlmRoutingDocument()),
            ActiveProviderOverride = LlmService.LLMProvider.OpenRouter,
            RouterConfigurationOverride = router => router.IsLocal ? null : new LlmService.RemoteLLMProviderConfiguration(
                LlmService.LLMProvider.OpenRouter, router.Name, "https://provider.test/v1/chat/completions", "key", "test/model"),
        };
        llm.ReplaceDataManager(bench.Manager);
        Active(llm);
        agent.ReplaceDataManager(bench.Manager);
        Active(agent);
        // Registered but not running, so a message to Klives fails at once instead of waiting for Discord to appear.
        var discord = (KliveBotDiscord)RuntimeHelpers.GetUninitializedObject(typeof(KliveBotDiscord));
        bench.Manager.activeServices = new List<OmniService> { agent, llm, bench.settings, discord };

        Set(typeof(OmniService), agent, "cancellationToken", new CancellationTokenSource());
        await (Task)typeof(AgentService).GetMethod("EnsureDirectories", All)!.Invoke(agent, null)!;
        var memory = new KliveAgentMemory(agent);
        typeof(AgentService).GetProperty(nameof(AgentService.Memory))!.SetValue(agent, memory);
        typeof(AgentService).GetProperty(nameof(AgentService.Scheduler))!.SetValue(agent, new KliveAgentScheduler(agent));
        typeof(AgentService).GetProperty(nameof(AgentService.Stats))!.SetValue(agent, new KliveAgentStats(bench.File("stats.json")));
        typeof(AgentService).GetProperty(nameof(AgentService.ServiceTools))!.SetValue(agent, new KliveAgentServiceTools(agent));
        Set(typeof(AgentService), agent, "brain", new KliveAgentBrain(agent, memory));
        // v2's catalog, empty: building the real one reads the whole source tree.
        Set(typeof(KliveAgentV2Runtime), agent.V2, "catalog", new OmniCatalog(Array.Empty<RouteEntry>(), Array.Empty<ServiceEntry>(), Array.Empty<Assembly>()));
        Set(typeof(KliveAgentV2Runtime), agent.V2, "catalogRouteCount", 0);
        Set(typeof(AgentService), agent, "initializationState", 1);
        Set(typeof(AgentService), agent, "durableStateReady", 1);

        bench.memoriesBefore = (await memory.GetAllMemoriesAsync()).Select(m => m.Id).ToHashSet();
        await bench.SetAsync("KliveAgent_Engine", engine, OmniSettingType.String);
        await bench.SetAsync("KliveAgent_StreamTokens", "False", OmniSettingType.Bool);
        await bench.SetAsync("KliveAgent_ComputerUseEnabled", "False", OmniSettingType.Bool);
        return bench;
    }

    public Task SetAsync(string name, string value, OmniSettingType type) => settings.SetOmniSetting(name, value, Agent.serviceID, Agent.GetName(), type);

    /// <summary>Stores a setting as an earlier run of the server would have: under another service ID.</summary>
    public Task SetFromEarlierRunAsync(string name, string value) => settings.SetOmniSetting(name, value, "11112222", Agent.GetName(), OmniSettingType.String);

    public bool HasSetting(string name) => settings.FindExistingSetting(name) != null;

    public static void Active(OmniService service) => Set(typeof(OmniService), service, "ServiceActive", true);

    private static void Set(Type type, object target, string field, object? value) => type.GetField(field, All)!.SetValue(target, value);

    public void Dispose()
    {
        // Memories live beside the test build, not in the bench's folder: left there, those of enough earlier runs
        // outrank the ones a later run looks for. Only this bench's own are in its list and not in the one it started with.
        try
        {
            Task.Run(async () =>
            {
                foreach (var memory in await Agent.Memory.GetAllMemoriesAsync())
                    if (!memoriesBefore.Contains(memory.Id)) await Agent.Memory.DeleteMemoryAsync(memory.Id);
            }).Wait(TimeSpan.FromSeconds(10));
        }
        catch { }
        try { ((CancellationTokenSource)typeof(OmniService).GetField("cancellationToken", All)!.GetValue(Agent)!).Cancel(); } catch { }
        protector.Dispose();
        try { Directory.Delete(folder, true); } catch { }
    }

    /// <summary>The model provider: answers the agent's requests from a script and keeps what it was sent.</summary>
    public sealed class Provider : HttpMessageHandler
    {
        private readonly Queue<(string Text, (string Name, object Args)[] Calls)> script = new();

        /// <summary>The tool names each agent request offered, in order.</summary>
        public readonly List<List<string>> Offered = new();
        /// <summary>When each agent request came in.</summary>
        public readonly List<DateTime> AskedUtc = new();
        /// <summary>When set, a request with tools completes it and is then never answered, only cancelled.</summary>
        public TaskCompletionSource? NeverAnswers;
        /// <summary>The last agent request, whole.</summary>
        public JObject? Last { get; private set; }

        public Provider Say(string text, params (string Name, object Args)[] calls)
        {
            lock (script) script.Enqueue((text, calls));
            return this;
        }

        /// <summary>What the model was given back for each call of the first scripted turn, by tool name.</summary>
        public List<(string Name, string Result)> Results { get; } = new();

        /// <summary>Every message of the last request that is not a tool result, as one text.</summary>
        public string Prompt => string.Join("\n", ((JArray)Last!["messages"]!).Where(m => (string?)m["role"] is "system" or "user").Select(m => m["content"]!.ToString()));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content == null) return new HttpResponseMessage(HttpStatusCode.NotFound);
            var body = JObject.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
            if (NeverAnswers is { } asked && body["tools"] is JArray { Count: > 0 })
            {
                asked.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            (string Text, (string Name, object Args)[] Calls) turn = ("{\"done\":true}", Array.Empty<(string, object)>());
            if (body["tools"] is JArray { Count: > 0 } tools)
                lock (script)
                {
                    Last = body;
                    AskedUtc.Add(DateTime.UtcNow);
                    Offered.Add(tools.Select(t => (string)t["function"]!["name"]!).ToList());
                    var messages = (JArray)body["messages"]!;
                    var names = messages.SelectMany(m => m["tool_calls"] as JArray ?? new JArray())
                        .ToDictionary(c => (string)c["id"]!, c => (string)c["function"]!["name"]!);
                    Results.Clear();
                    Results.AddRange(messages.Where(m => (string?)m["role"] == "tool")
                        .Select(m => (names[(string)m["tool_call_id"]!], m["content"]!.ToString())));
                    turn = script.Count > 0 ? script.Dequeue() : ("Everything is done and reported above.", Array.Empty<(string, object)>());
                }
            var message = new JObject { ["role"] = "assistant", ["content"] = turn.Text };
            if (turn.Calls.Length > 0)
                message["tool_calls"] = new JArray(turn.Calls.Select(c => new JObject
                {
                    ["id"] = "call_" + Guid.NewGuid().ToString("N")[..12], ["type"] = "function",
                    ["function"] = new JObject { ["name"] = c.Name, ["arguments"] = JsonConvert.SerializeObject(c.Args) },
                }));
            var reply = new JObject
            {
                ["id"] = "gen", ["model"] = "test/model",
                ["choices"] = new JArray(new JObject { ["index"] = 0, ["finish_reason"] = turn.Calls.Length > 0 ? "tool_calls" : "stop", ["message"] = message }),
                ["usage"] = new JObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 1, ["total_tokens"] = 11 },
            };
            if ((bool?)body["stream"] == true)
            {
                for (int i = 0; i < turn.Calls.Length; i++) message["tool_calls"]![i]!["index"] = i;
                reply["choices"] = new JArray(new JObject { ["index"] = 0, ["finish_reason"] = turn.Calls.Length > 0 ? "tool_calls" : "stop", ["delta"] = message });
                return new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("data: " + reply.ToString(Formatting.None) + "\n\ndata: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(reply.ToString(), Encoding.UTF8, "application/json") };
        }
    }
}
