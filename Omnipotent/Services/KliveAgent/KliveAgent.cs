using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveAgent.Talk;
using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Threading;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveAgent
{
    public class KliveAgent : OmniService
    {
        private const int InitializationStateStarting = 0;
        private const int InitializationStateReady = 1;
        private const int InitializationStateFailed = 2;

        public KliveAgentMemory Memory { get; private set; }
        public KliveAgentBackgroundTasks BackgroundTasks { get; private set; }
        public KliveAgentScheduler Scheduler { get; private set; }
        public KliveAgentCapabilityRegistry Capabilities { get; private set; }

        /// <summary>Direct, schema'd access to every other OmniService — the Service Surface. See
        /// KliveAgentServiceTools.</summary>
        public KliveAgentServiceTools ServiceTools { get; private set; }
        public KliveAgentStats Stats { get; private set; } = null!;

        /// <summary>How long each tool really takes here, and which tool to use first for a job. See
        /// KliveAgentToolSpeed. Null until start-up has loaded it.</summary>
        public KliveAgentToolSpeed? ToolSpeed { get; private set; }

        /// <summary>The same record for v2's tools. A record and file of its own: v1's prompt block, tool_speed answer
        /// and gate read every row of <see cref="ToolSpeed"/>, and v2's calls must not change what v1 is told.</summary>
        internal KliveAgentToolSpeed? V2ToolSpeed { get; private set; }
        private KliveAgentAttachments? attachments;
        public KliveAgentAttachments Attachments => attachments ??= new KliveAgentAttachments();
        private KliveAgentPromptCache? promptCache;
        public KliveAgentPromptCache PromptCache => promptCache ??= new KliveAgentPromptCache();
        private KliveAgentComputer? computer;
        /// <summary>KliveAgent's computer: its own isolated desktop by default, or the host desktop.</summary>
        public KliveAgentComputer Computer => computer ??= new KliveAgentComputer(this);

        private V2.KliveAgentV2Runtime? v2Runtime;
        private V2.KliveAgentV2Engine? v2Engine;

        /// <summary>What v2 runs share: the catalog of routes, services and types, the route caller, the Roslyn host.</summary>
        internal V2.KliveAgentV2Runtime V2 => LazyInitializer.EnsureInitialized(ref v2Runtime, () => new V2.KliveAgentV2Runtime(this))!;

        /// <summary>The v2 run loop (see Services/KliveAgent/V2).</summary>
        internal V2.KliveAgentV2Engine V2Engine => LazyInitializer.EnsureInitialized(ref v2Engine, () => new V2.KliveAgentV2Engine(this))!;

        /// <summary>Whether a turn runs on the v2 engine: the conversation's own choice, else the KliveAgent_Engine
        /// setting ("v1" until the goal suite passes). A spoken conversation stays on v1.</summary>
        internal async Task<bool> UsesV2EngineAsync(string conversationId)
        {
            if (Talk.GetListener(conversationId) != null) return false;
            return await PrefersV2EngineAsync(conversationId);
        }

        /// <summary>Whether the conversation's pin, else the KliveAgent_Engine setting, asks for v2, whether or
        /// not talk is attached. A turn that runs on v1 because talk is attached reads this to know that the
        /// conversation wanted v2's holds on money and messaging.</summary>
        internal async Task<bool> PrefersV2EngineAsync(string conversationId)
        {
            if (conversations.TryGetValue(conversationId, out var conversation) && NormalizeEngine(conversation.Engine) is { } own)
                return own == "v2";
            string engine = await GetStringOmniSetting("KliveAgent_Engine", "v1", false, false) ?? "v1";
            return string.Equals(engine.Trim(), "v2", StringComparison.OrdinalIgnoreCase);
        }

        internal static string? NormalizeEngine(string? engine) =>
            (engine ?? "").Trim().ToLowerInvariant() switch { "v1" => "v1", "v2" => "v2", _ => null };

        /// <summary>Sets the engine a conversation's turns run on ("v1", "v2", or null/"default" to follow the setting).</summary>
        internal async Task<bool> SetConversationEngineAsync(string conversationId, string? engine)
        {
            if (!IsSafeIdentifier(conversationId)) return false;
            try { await EnsureConversationLoadedAsync(conversationId); } catch (IOException) { }
            if (!conversations.TryGetValue(conversationId, out var conversation)) return false;
            lock (ConversationSync(conversationId)) conversation.Engine = NormalizeEngine(engine);
            await PersistConversationAsync(conversation);
            return true;
        }

        /// <summary>The engine a chat message asked for: pins the conversation to it (creating the entry for a new
        /// chat, whose first message then runs on it). "default" clears the pin; null changes nothing.</summary>
        internal async Task PinConversationEngineAsync(string conversationId, string? engine)
        {
            if (engine == null || !IsSafeIdentifier(conversationId)) return;
            // A conversation on disk that could not be read gets no empty stand-in here: the message's own
            // load then refuses it, where an entry added here was saved over the unread history.
            try { await EnsureConversationLoadedAsync(conversationId); } catch (IOException) { return; }
            var conversation = conversations.GetOrAdd(conversationId, id => new AgentConversation { ConversationId = id, SourceChannel = AgentSourceChannel.API });
            string? pin = NormalizeEngine(engine);
            bool save;
            lock (ConversationSync(conversationId))
            {
                save = !string.Equals(conversation.Engine, pin, StringComparison.Ordinal) && conversation.Messages?.Count > 0;
                conversation.Engine = pin;
            }
            // A new chat's pin is saved with its first message; a changed pin on an existing one is saved now.
            if (save) await PersistConversationAsync(conversation);
        }

        /// <summary>A new, empty conversation pinned to an engine (the goal suite runs each goal in its own).</summary>
        internal string CreateConversation(string? engine, AgentSourceChannel channel = AgentSourceChannel.API)
        {
            string id = Guid.NewGuid().ToString("N");
            conversations[id] = new AgentConversation { ConversationId = id, SourceChannel = channel, Engine = NormalizeEngine(engine) };
            return id;
        }

        /// <summary>A finished run's status. v1 runs: Success. v2 runs carry an outcome, and only "failed" is a
        /// failed run: a goal that ended partial, blocked or waiting for Klives's OK finished honestly, and
        /// showing it red would hide the question it asks (the outcome says how the goal went).</summary>
        internal static AgentTaskStatus RunStatusFor(AgentChatResponse response) =>
            response.Outcome switch
            {
                null => response.Success ? AgentTaskStatus.Completed : AgentTaskStatus.Failed,
                "failed" => AgentTaskStatus.Failed,
                _ => AgentTaskStatus.Completed,
            };
        private KliveAgentSecretGuard? secretGuard;
        /// <summary>Keeps literal secrets out of what a run stores and serves. See KliveAgentSecretGuard.</summary>
        public KliveAgentSecretGuard SecretGuard =>
            LazyInitializer.EnsureInitialized(ref secretGuard, () => KliveAgentSecretGuard.ForService(this));
        /// <summary>Leaves out of a pending-run poll what the caller already holds. See KliveAgentRunTrimmer.</summary>
        internal KliveAgentRunTrimmer RunTrimmer { get; } = new();

        /// <summary>Talk mode: which conversations have a live spoken session attached, and the warm
        /// model session behind each.</summary>
        public KliveAgentTalkHub Talk { get; } = new();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> talkWarmGates = new(StringComparer.OrdinalIgnoreCase);

        // Codebase intelligence subsystems (spec Ch. 3, 4, 7)
        public KliveAgentCodebaseIndex CodebaseIndex { get; private set; }
        public KliveAgentSymbolGraph SymbolGraph { get; private set; }
        public KliveAgentRepoMap RepoMap { get; private set; }

        private KliveAgentBrain brain;
        private readonly ConcurrentDictionary<string, AgentConversation> conversations = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, AgentPendingChatResponse> pendingApiResponses = new();
        private readonly ConcurrentDictionary<string, string> activeRunByConversation = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, string> runByClientMessage = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> conversationAdmissionGates = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> conversationExecutionGates = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> conversationPersistGates = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> runPersistGates = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, object> conversationSyncs = new(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, byte> scheduledRunPersists = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, AgentLongTermJobLink> longTermJobs = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> jobByClientId = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, AgentNotification> notifications = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim longTermJobCreationGate = new(1, 1);
        private static readonly Regex SafeId = new(@"^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private int initializationState = InitializationStateStarting;
        private int durableStateReady;
        private long serviceGeneration;
        private string initializationMessage = "KliveAgent is initializing.";
        // 0..100 setup progress for the website's loading bar; 100 == ready to talk. Advanced step-by-step
        // through ServiceMain so the bar reflects the chat prerequisites actually warming up.
        private volatile int initializationProgress = 0;
        private volatile int codebaseProgress;
        private volatile string codebaseMessage = "Codebase intelligence is warming up.";

        // Discord DM handler delegate — set by KliveBotDiscord when agent is active.
        // Args: (messageContent, channelId, authorDiscordId). KliveAgent only serves Klives over Discord.
        public Func<string, string, ulong, Task<string>> DiscordDMHandler { get; private set; }

        public KliveAgent()
        {
            name = "KliveAgent";
            threadAnteriority = ThreadAnteriority.Standard;
        }

        /// <summary>
        /// Publishes every catalogued service operation into the capability registry, so
        /// /kliveagent/capabilities and the dashboard's capability browser show what the agent can
        /// actually do. Before this the registry was reachable but empty — nothing ever called
        /// RegisterCapability — so those routes always returned [].
        /// </summary>
        private void PublishServiceCapabilities()
        {
            try
            {
                foreach (var operation in ServiceTools.Registry.Operations)
                {
                    var op = operation;
                    Capabilities.RegisterCapability(new AgentCapabilityDefinition
                    {
                        Name = $"{op.ToolName}.{op.Op}",
                        DisplayName = $"{op.ServiceDisplayName}: {op.Op}",
                        Category = op.ServiceToolBase,
                        Description = op.Description,
                        PermissionTier = op.Destructive ? AgentCapabilityPermissionTier.Dangerous
                            : op.Mutating ? AgentCapabilityPermissionTier.Moderate
                            : AgentCapabilityPermissionTier.Safe,
                        RequiresConfirmation = op.Destructive,
                    },
                    async (request, context) =>
                    {
                        // The registry hands arguments over as a loose dictionary; the invoker owns
                        // validation and coercion, so hand it the JSON and let it apply the contract.
                        var args = Newtonsoft.Json.Linq.JObject.FromObject(
                            request.Arguments ?? new Dictionary<string, object?>());
                        var result = await ServiceTools.Invoker.ExecuteAsync(op, args, cancellationToken.Token);
                        return new AgentCapabilityInvocationResult
                        {
                            Success = result.Success,
                            Message = result.Text,
                            ErrorMessage = result.Success ? null : result.Text,
                        };
                    });
                }
            }
            catch (Exception ex)
            {
                // A capability browser that fails to populate must never stop the agent starting.
                ServiceLogError(ex, "Failed to publish service capabilities.");
            }
        }

        /// <summary>
        /// Fetches a budgeted cross-system knowledge block (KliveRAG) for the system prompt. Resolves the
        /// service lazily and fails soft — returns "" if KliveRAG is absent, cold, slow or errors, so the
        /// prompt build never blocks or breaks when the index isn't there. Races a short timeout.
        /// </summary>
        public async Task<string> SearchKnowledgeForPromptAsync(string userMessage, int maxTokens)
        {
            try
            {
                var rag = GetActiveServices()
                    .OfType<Omnipotent.Services.KliveRAG.KliveRAG>()
                    .FirstOrDefault(s => s.IsServiceActive());
                if (rag == null) return string.Empty;
                return await rag.SearchForPromptAsync(userMessage, maxTokens, TimeSpan.FromMilliseconds(400));
            }
            catch { return string.Empty; }
        }

        // ── Talk mode ──

        /// <summary>
        /// Serves one voice WebSocket (talk mode on GPT-Live) for as long as it stays open. Authorization
        /// has already been checked by the route; this validates the conversation and starts the session.
        /// <paramref name="speaker"/> is the signed-in profile's name: spoken turns are queued under it.
        /// </summary>
        internal async Task RunVoiceSessionAsync(WebSocket socket, NameValueCollection query, string? speaker)
        {
            async Task Refuse(int code, string reason)
            {
                try { await socket.CloseAsync((WebSocketCloseStatus)code, reason, CancellationToken.None); } catch { }
            }

            string conversationId = query["conversationId"] ?? string.Empty;
            if (!IsSafeIdentifier(conversationId)) { await Refuse(4400, "A valid conversationId is required."); return; }
            if (!TryGetApiAvailability(out _, out var unavailable)) { await Refuse(4503, Clip(unavailable, 120)); return; }

            var settings = await KliveAgentTalkSettings.LoadAsync(this);
            if (!settings.Enabled) { await Refuse(4403, "Talk mode is turned off (KliveAgent_TalkEnabled)."); return; }
            var llm = GetActiveServices().OfType<KliveLLM.KliveLLM>().FirstOrDefault();
            if (llm == null) { await Refuse(4503, "KliveLLM is not running."); return; }

            if (conversations.TryGetValue(conversationId, out var canonical)) conversationId = canonical.ConversationId;
            var session = new KliveAgentVoiceSession(new KliveAgentTalkBackend(this, speaker), new KliveLLMTalkVoice(llm), socket,
                conversationId, settings);
            await session.RunAsync();

            static string Clip(string text, int max) => text.Length <= max ? text : text[..max];
        }

        /// <summary>The conversation's finished messages, oldest first (at most <paramref name="max"/>), for
        /// a voice session to start with. Empty for a conversation nobody has written to yet.</summary>
        internal IReadOnlyList<(bool User, string Text)> RecentTalkHistory(string conversationId, int max)
        {
            if (max <= 0 || !conversations.TryGetValue(conversationId, out var conversation)) return Array.Empty<(bool, string)>();
            lock (conversation.SyncRoot)
            {
                return (conversation.Messages ?? new List<AgentMessage>())
                    .Where(m => !string.Equals(m.DeliveryStatus, "running", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(m.Content))
                    .TakeLast(max)
                    .Select(m => (m.Role == AgentMessageRole.User, m.Content))
                    .ToList();
            }
        }

        /// <summary>
        /// Opens the warm spoken conversation ahead of the turn that needs it (talk start, and again when
        /// Klives starts speaking after a long silence). Skipped while a run is active — the run owns the
        /// session and leaves it warm — and when another warm-up for the same conversation is in flight.
        /// </summary>
        internal async Task EnsureTalkSessionAsync(string conversationId, ITalkListener listener, CancellationToken cancellationToken)
        {
            var currentBrain = brain;
            if (currentBrain == null || !TryGetApiAvailability(out _, out _)) return;
            var warmGate = talkWarmGates.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));
            if (!await warmGate.WaitAsync(0, CancellationToken.None)) return;
            try
            {
                if (activeRunByConversation.ContainsKey(conversationId)) return;
                var executionGate = conversationExecutionGates.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));
                if (!await executionGate.WaitAsync(0, CancellationToken.None)) return;
                try
                {
                    // A brand-new conversation has no history yet; build against an empty one rather
                    // than register a conversation nobody has written to.
                    var conversation = conversations.TryGetValue(conversationId, out var existing)
                        ? existing
                        : new AgentConversation { ConversationId = conversationId, SourceChannel = AgentSourceChannel.API };
                    await currentBrain.EnsureTalkSessionAsync(conversation, listener, cancellationToken);
                }
                finally { executionGate.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { await ServiceLogError(ex, "[KliveAgent] Talk warm-up failed.", false); }
            finally { warmGate.Release(); }
        }

        /// <summary>Memory/knowledge context for a provisional transcript, fetched during the pause before
        /// the turn is committed. Null when there is nothing to fetch it with.</summary>
        internal Task<string?> PrepareTalkTurnContextAsync(string text)
        {
            var currentBrain = brain;
            if (currentBrain == null || string.IsNullOrWhiteSpace(text)) return Task.FromResult<string?>(null);
            return Prepare();

            async Task<string?> Prepare()
            {
                try { return await currentBrain.BuildTalkContextAsync(text, TimeSpan.FromMilliseconds(1200)); }
                catch { return null; }
            }
        }

        /// <summary>
        /// Fetches a budgeted block of accounts from the global shared registry for the system prompt,
        /// so the agent reuses existing accounts instead of creating duplicates. Resolves the service
        /// lazily and fails soft — returns "" if the registry is absent/down.
        /// </summary>
        public Task<string> DescribeAccountsForPromptAsync(int maxTokens)
        {
            try
            {
                var reg = GetActiveServices()
                    .OfType<Omnipotent.Services.AccountRegistry.AccountRegistry>()
                    .FirstOrDefault(s => s.IsServiceActive());
                return Task.FromResult(reg?.DescribeForPrompt("KliveAgent", maxTokens) ?? string.Empty);
            }
            catch { return Task.FromResult(string.Empty); }
        }

        protected override async void ServiceMain()
        {
            var serviceToken = cancellationToken.Token;
            long generation = Interlocked.Increment(ref serviceGeneration);
            bool Superseded() =>
                serviceToken.IsCancellationRequested
                || generation != Volatile.Read(ref serviceGeneration);

            Interlocked.Exchange(ref initializationState, InitializationStateStarting);
            Interlocked.Exchange(ref durableStateReady, 0);
            initializationProgress = 0;
            initializationMessage = "KliveAgent is initializing.";
            CodebaseIndex = null;
            SymbolGraph = null;
            RepoMap = null;
            codebaseProgress = 0;
            codebaseMessage = "Codebase intelligence is warming up.";

            // Status must exist even when the feature is disabled, otherwise the website polls a
            // nonexistent endpoint forever instead of showing a truthful disabled state.
            var routes = new KliveAgentRoutes(this);
            await routes.RegisterRoutes();
            if (Superseded()) return;
            await ServiceLog("[KliveAgent] API routes registered.");

            try
            {
                // Durable history/results remain useful when the model is disabled or its heavier
                // initialization fails. Load them before the execution-readiness gate.
                await EnsureDirectories();
                if (Superseded()) return;
                // Off unless KliveAgent_MaskStoredConversationsOnce is switched on: rewrites the stored files
                // (keeping the originals) before anything below reads them.
                await SecretGuard.RunStoredPassIfEnabledAsync(this, serviceToken);
                if (Superseded()) return;
                await LoadConversationsAsync();
                if (Superseded()) return;
                await LoadChatRunsAsync();
                if (Superseded()) return;
                await LoadLongTermJobsAsync();
                if (Superseded()) return;
                await LoadNotificationsAsync();
                if (Superseded()) return;
                Interlocked.Exchange(ref durableStateReady, 1);
                _ = MonitorLongTermJobsAsync(serviceToken);
            }
            catch (Exception ex)
            {
                if (Superseded()) return;
                initializationMessage = $"KliveAgent durable state failed to load: {ex.Message}";
                Interlocked.Exchange(ref durableStateReady, -1);
                Interlocked.Exchange(ref initializationState, InitializationStateFailed);
                await ServiceLogError(ex, "[KliveAgent] Durable state initialization failed.");
                return;
            }

            await KliveAgentRunSettings.DeleteRetiredModelSettingsAsync(this);
            if (Superseded()) return;

            var enabled = await GetBoolOmniSetting("KliveAgent_Enabled", defaultValue: true);
            if (Superseded()) return;
            if (!enabled)
            {
                initializationMessage = "KliveAgent is disabled via OmniSettings.";
                Interlocked.Exchange(ref initializationState, InitializationStateFailed);
                await ServiceLog("[KliveAgent] Service is disabled via OmniSettings. Exiting.");
                return;
            }

            await ServiceLog("[KliveAgent] Initializing...");

            // Runs read it themselves. Read here too, so the choice is on the OmniSettings page before the first run.
            try { await KliveAgentRunSettings.ReadFixedThinkingAsync(this); }
            catch (Exception ex) { await ServiceLogError(ex, "[KliveAgent] The thinking level could not be read."); }
            if (Superseded()) return;

            try
            {
                SetInitProgress(3, "Warming up internal subsystems…");

                Stats = new KliveAgentStats(Path.Combine(
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentDirectory),
                    "KliveAgentStats.json"))
                {
                    ErrorLogger = (ex, msg) => _ = ServiceLogError(ex, msg, false),
                    Alert = alert => _ = RaiseHealthAlertAsync(alert)
                };
                await Stats.InitializeAsync();
                if (Superseded()) return;

                var toolSpeed = new KliveAgentToolSpeed(Path.Combine(
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentDirectory), "ToolSpeed.json"));
                await toolSpeed.LoadAsync();
                ToolSpeed = toolSpeed;
                var v2ToolSpeed = new KliveAgentToolSpeed(Path.Combine(
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentDirectory), "ToolSpeedV2.json"));
                await v2ToolSpeed.LoadAsync();
                V2ToolSpeed = v2ToolSpeed;

                // Scripts are JavaScript (KliveAgentJsEngine, owned by the brain): nothing to compile, so
                // there is no script host to build or warm up here any more. The Roslyn warm-up this replaced
                // built ~80 MB of reference metadata at every start.
                SetInitProgress(30, "Loading memory…");
                Memory = new KliveAgentMemory(this);
                await Memory.InitializeAsync();
                if (Superseded()) return;

                // One-shot cleanup of legacy auto-saved "completed task" changelog memories.
                // The previous brain auto-recorded every successful turn, which polluted prompts.
                // Real memories (durable facts about reality) are preserved.
                try
                {
                    var pruned = await Memory.PruneAutoCompletedTaskMemoriesAsync();
                    if (pruned > 0)
                        await ServiceLog($"[KliveAgent] Pruned {pruned} legacy auto-completed-task memor{(pruned == 1 ? "y" : "ies")}.");
                }
                catch (Exception pruneEx)
                {
                    await ServiceLogError(pruneEx, "[KliveAgent] Memory prune failed (non-fatal).");
                }

                SetInitProgress(45, "Restoring background tasks…");
                // The last instance's tasks were stopped with its token; let them write how they ended
                // before their records are read.
                if (BackgroundTasks is { } previousTasks) await previousTasks.StopAllAsync(TimeSpan.FromSeconds(15));
                if (Superseded()) return;
                BackgroundTasks = new KliveAgentBackgroundTasks(this, serviceToken);
                await BackgroundTasks.InitializeAsync();
                if (Superseded()) return;

                // Prospective memory: durable future intentions that fire as full agent turns.
                Scheduler = new KliveAgentScheduler(this);
                await Scheduler.InitializeAsync();
                if (Superseded()) return;

                Capabilities = new KliveAgentCapabilityRegistry(this);

                // The Service Surface: dedicated + universal tools over every OmniService. The
                // catalogue itself is built from assembly metadata (no live services needed), so this
                // is cheap and cannot be affected by service startup order.
                ServiceTools = new KliveAgentServiceTools(this);
                PublishServiceCapabilities();

                SetInitProgress(88, "Preparing the agent brain…");
                brain = new KliveAgentBrain(this, Memory);

                // Set up Discord DM handler
                DiscordDMHandler = HandleDiscordDM;

                SetInitProgress(100, "KliveAgent is ready.");
                Interlocked.Exchange(ref initializationState, InitializationStateReady);
                // Chat needs the durable state, memory and execution surface. Build optional code
                // intelligence in the background so a cold repository cannot block conversation.
                _ = Task.Run(() => WarmCodebaseAsync(serviceToken, generation), serviceToken);
                // The page's cache statistics read from memory after this; only new lines are parsed later.
                PromptCache.Warm();
                // v2's catalog and script host, off the request path, when v2 is the engine.
                _ = Task.Run(async () =>
                {
                    try
                    {
                        string engine = await GetStringOmniSetting("KliveAgent_Engine", "v1", false, false) ?? "v1";
                        if (string.Equals(engine.Trim(), "v2", StringComparison.OrdinalIgnoreCase)) V2.WarmInBackground();
                    }
                    catch { /* the first v2 run warms it */ }
                }, serviceToken);

                // Background watchdog: cancels hung (zero-progress) runs and evicts stale pending entries.
                _ = RunPendingRunWatchdogAsync(serviceToken);

                // Fire scheduled tasks only once the agent can actually take messages; tasks that
                // came due while offline fire on the first tick with an explicit lateness note.
                Scheduler.StartLoop(serviceToken);

                // Work the last process was doing when it went down picks up where it left off.
                _ = Task.Run(() => ResumeInterruptedRunsAsync(serviceToken, generation), serviceToken);

                await ServiceLog("[KliveAgent] Chat is ready; codebase intelligence is warming in the background.");
            }
            catch (Exception ex)
            {
                if (Superseded()) return;
                initializationMessage = $"KliveAgent failed to initialize: {ex.Message}";
                Interlocked.Exchange(ref initializationState, InitializationStateFailed);
                await ServiceLogError(ex, "[KliveAgent] Initialization failed.");
            }
        }

        private async Task WarmCodebaseAsync(CancellationToken serviceToken, long generation)
        {
            bool Current() => !serviceToken.IsCancellationRequested && generation == Volatile.Read(ref serviceGeneration);
            if (!Current()) return;
            try
            {
                var index = new KliveAgentCodebaseIndex(ResolveCodebaseRoot(),
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentIndexDirectory));
                codebaseProgress = 10;
                codebaseMessage = "Indexing the codebase…";
                await index.InitializeAsync(serviceToken);
                if (!Current()) return;
                codebaseProgress = 75;
                codebaseMessage = "Building the symbol graph…";
                var graph = new KliveAgentSymbolGraph(index);
                await graph.BuildAsync(serviceToken);
                if (!Current()) return;
                // Publish complete subsystems; queries never see a half-built initial index.
                CodebaseIndex = index;
                SymbolGraph = graph;
                RepoMap = new KliveAgentRepoMap(index, graph);
                // The script tools' class catalogue (FindProjectClass, GetMethodDocumentation…) is built
                // on first use; build it here so no script pays for it inside its 30s limit.
                try { new ScriptGlobals(this, serviceToken).FindProjectClass(nameof(KliveAgent)); } catch { }
                codebaseProgress = 100;
                codebaseMessage = "Codebase intelligence is ready.";
                await ServiceLog("[KliveAgent] Codebase intelligence is ready.");
            }
            catch (OperationCanceledException) when (!Current()) { }
            catch (Exception ex)
            {
                if (!Current()) return;
                codebaseProgress = -1;
                codebaseMessage = "Codebase intelligence failed to warm up; direct file tools remain available.";
                await ServiceLogError(ex, "[KliveAgent] Background codebase initialization failed.");
            }
        }

        public object GetCodebaseInitializationStatus() => new
        {
            ready = codebaseProgress == 100,
            state = codebaseProgress < 0 ? "failed" : codebaseProgress == 100 ? "ready" : "starting",
            progress = Math.Max(0, codebaseProgress),
            message = codebaseMessage
        };

        public bool TryGetApiAvailability(out HttpStatusCode statusCode, out string message)
        {
            var currentState = Volatile.Read(ref initializationState);
            if (currentState == InitializationStateReady)
            {
                statusCode = HttpStatusCode.OK;
                message = string.Empty;
                return true;
            }

            if (currentState == InitializationStateFailed)
            {
                statusCode = HttpStatusCode.ServiceUnavailable;
                message = initializationMessage;
                return false;
            }

            statusCode = HttpStatusCode.Accepted;
            message = initializationMessage;
            return false;
        }

        /// <summary>Advance the setup progress (0..100) + the human-readable step message the website's
        /// loading bar shows while KliveAgent warms up.</summary>
        private void SetInitProgress(int percent, string message)
        {
            initializationProgress = Math.Clamp(percent, 0, 100);
            initializationMessage = message;
        }

        /// <summary>Setup status for the website's loading bar. ready == true (progress 100) means the agent
        /// can be talked to. Safe to call at any time, including before initialization finishes.</summary>
        public (bool ready, string state, int progress, string message) GetInitializationStatus()
        {
            var currentState = Volatile.Read(ref initializationState);
            string state = currentState switch
            {
                InitializationStateReady => "ready",
                InitializationStateFailed => "failed",
                _ => "starting",
            };
            int progress = currentState == InitializationStateReady ? 100 : Math.Clamp(initializationProgress, 0, 100);
            return (currentState == InitializationStateReady, state, progress, initializationMessage);
        }

        // ── Codebase Root Resolution ──

        internal static string ResolveCodebaseRoot()
        {
            var candidates = new[]
            {
                AppDomain.CurrentDomain.BaseDirectory,
                OmniPaths.CodebaseDirectory
            };
            foreach (var candidate in candidates)
            {
                var dir = candidate;
                for (int i = 0; i < 8 && dir != null; i++)
                {
                    if (File.Exists(Path.Combine(dir, "Omnipotent.sln")) ||
                        Directory.Exists(Path.Combine(dir, "Omnipotent")))
                        return dir;
                    dir = Path.GetDirectoryName(dir);
                }
            }
            return AppDomain.CurrentDomain.BaseDirectory;
        }

        // ── Message Handling ──

        public async Task<AgentChatResponse> HandleIncomingMessage(
            string message,
            AgentSourceChannel channel,
            string conversationId = null,
            string senderName = null,
            Action<AgentProgressUpdate> onProgress = null,
            CancellationToken cancellationToken = default,
            string requestId = null,
            bool messageAlreadyRecorded = false,
            AgentChatRunControl runControl = null,
            Action<AgentSteeringMessage> onSteeringApplied = null,
            long? expectedServiceGeneration = null,
            IReadOnlyList<AgentAttachment>? messageAttachments = null,
            bool background = false,
            KliveAgentToolProfile toolProfile = KliveAgentToolProfile.Full)
        {
            toolProfile = KliveAgentToolProfiles.For(senderName, toolProfile);
            if (!TryGetApiAvailability(out _, out var availabilityMessage))
            {
                return new AgentChatResponse
                {
                    Success = false,
                    Response = availabilityMessage,
                    ErrorMessage = availabilityMessage
                };
            }

            var enabled = await GetBoolOmniSetting("KliveAgent_Enabled", defaultValue: true);
            if (!enabled)
            {
                return new AgentChatResponse
                {
                    Success = false,
                    Response = "KliveAgent is currently disabled.",
                    ErrorMessage = "KliveAgent is disabled via OmniSettings."
                };
            }

            // Get or create conversation
            if (string.IsNullOrEmpty(conversationId))
            {
                conversationId = Guid.NewGuid().ToString("N");
            }
            requestId ??= Guid.NewGuid().ToString("N");
            if (!IsSafeIdentifier(conversationId))
                return InvalidIdentifierResponse("conversationId", conversationId);
            await EnsureConversationLoadedAsync(conversationId);

            var executionGate = conversationExecutionGates.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));
            if (executionGate.CurrentCount == 0)
            {
                try
                {
                    onProgress?.Invoke(new AgentProgressUpdate
                    {
                        Phase = "waiting",
                        StatusNote = "waiting for the previous run in this conversation to finish stopping",
                    });
                }
                catch { }
            }
            await executionGate.WaitAsync(cancellationToken);
            try
            {

            var conversation = conversations.GetOrAdd(conversationId, _ => new AgentConversation
            {
                ConversationId = conversationId,
                SourceChannel = channel
            });

            if (!messageAlreadyRecorded)
                await RecordAcceptedUserMessageAsync(conversation, requestId, message, senderName,
                    attachments: messageAttachments);

            // Process through the brain. Everything it reports for the record (script results, activity
            // lines) passes the secret guard first, so neither the run nor the conversation holds a
            // literal key; the brain keeps its own real results for the model.
            // Which engine runs this turn: KliveAgent_Engine "v1" (default until the goal suite passes) or "v2".
            // A spoken conversation stays on v1, whose talk path keeps state v2 doesn't have yet.
            bool useV2 = await UsesV2EngineAsync(conversation.ConversationId);
            var response = SecretGuard.MaskResponse(await (useV2
                ? V2Engine.ProcessMessageAsync(message, conversation, senderName,
                    SecretGuard.Wrap(onProgress), cancellationToken, runControl, onSteeringApplied, messageAttachments, background, toolProfile)
                : brain.ProcessMessageAsync(message, conversation, senderName,
                    SecretGuard.Wrap(onProgress), cancellationToken, runControl, onSteeringApplied, messageAttachments, background, toolProfile)))!;

            if (expectedServiceGeneration.HasValue
                && expectedServiceGeneration.Value != Volatile.Read(ref serviceGeneration))
                throw new OperationCanceledException(
                    "KliveAgent restarted before this run could commit its terminal state.");
            await CompleteConversationTurnAsync(conversation, requestId, response,
                !cancellationToken.IsCancellationRequested ? (RunStatusFor(response) == AgentTaskStatus.Completed ? "completed" : "failed")
                : runControl?.StopReason == AgentChatRunControl.StopReasonShutdown ? "interrupted" : "cancelled");

            // CompleteConversationTurnAsync already awaited the durable conversation write.

            return response;
            }
            finally
            {
                executionGate.Release();
            }
        }

        public bool TryGetDurableApiAvailability(out HttpStatusCode statusCode, out string message)
        {
            int state = Volatile.Read(ref durableStateReady);
            if (state == 1)
            {
                statusCode = HttpStatusCode.OK;
                message = string.Empty;
                return true;
            }
            statusCode = HttpStatusCode.ServiceUnavailable;
            message = state < 0
                ? "KliveAgent's durable state failed to load."
                : "KliveAgent is restoring durable state.";
            return false;
        }

        public async Task<AgentChatResponse> QueueIncomingApiMessageAsync(
            string message,
            string conversationId = null,
            string senderName = null,
            string clientMessageId = null,
            IReadOnlyList<AgentAttachment>? messageAttachments = null,
            AgentPendingChatResponse? resumedFrom = null,
            bool background = false,
            bool allowAutoResume = true,
            AgentSourceChannel sourceChannel = AgentSourceChannel.API,
            AgentScheduledTask? firedTask = null,
            KliveAgentToolProfile toolProfile = KliveAgentToolProfile.Full)
        {
            toolProfile = resumedFrom == null ? KliveAgentToolProfiles.For(senderName, toolProfile)
                : KliveAgentToolProfiles.For(resumedFrom.SenderName, resumedFrom.ToolProfile);
            if (!TryGetApiAvailability(out _, out var availabilityMessage))
                return new AgentChatResponse { Success = false, Response = availabilityMessage, ErrorMessage = availabilityMessage };

            if (!await GetBoolOmniSetting("KliveAgent_Enabled", defaultValue: true))
                return new AgentChatResponse
                {
                    Success = false,
                    Response = "KliveAgent is currently disabled.",
                    ErrorMessage = "KliveAgent is disabled via OmniSettings."
                };

            conversationId ??= Guid.NewGuid().ToString("N");
            if (!IsSafeIdentifier(conversationId))
                return InvalidIdentifierResponse("conversationId", conversationId);
            if (!string.IsNullOrWhiteSpace(clientMessageId) && !IsSafeIdentifier(clientMessageId))
                return InvalidIdentifierResponse("clientMessageId", clientMessageId);
            try { await EnsureConversationLoadedAsync(conversationId); }
            catch (IOException ex)
            {
                return new AgentChatResponse { Success = false, Response = ex.Message, ErrorMessage = ex.Message };
            }

            var admissionGate = conversationAdmissionGates.GetOrAdd(conversationId, _ => new SemaphoreSlim(1, 1));
            await admissionGate.WaitAsync();
            try
            {
                if (conversations.TryGetValue(conversationId, out var canonicalConversation))
                    conversationId = canonicalConversation.ConversationId;
                string idempotencyKey = ClientMessageKey(conversationId, clientMessageId);
                if (idempotencyKey != null && runByClientMessage.TryGetValue(idempotencyKey, out var knownRequestId)
                    && pendingApiResponses.TryGetValue(knownRequestId, out var known))
                {
                    var priorSteer = known.SteeringMessages.FirstOrDefault(x => x.ClientMessageId == clientMessageId);
                    string priorPayload = priorSteer?.Message ?? known.UserMessage;
                    if (!string.Equals(priorPayload?.Trim(), message.Trim(), StringComparison.Ordinal)
                        || !SameAttachments(known.Attachments, messageAttachments))
                        return new AgentChatResponse
                        {
                            Success = false,
                            ConversationId = conversationId,
                            ClientMessageId = clientMessageId,
                            PendingRequestId = knownRequestId,
                            Response = "clientMessageId was already used for a different message.",
                            ErrorMessage = "Idempotency keys cannot be reused with a different payload."
                        };
                    return PendingReceipt(known, wasSteering: priorSteer != null, acceptedMessageId: priorSteer?.MessageId);
                }
                if (clientMessageId != null
                    && conversations.TryGetValue(conversationId, out var existingConversation))
                {
                    lock (ConversationSync(conversationId))
                    {
                        var existingUser = existingConversation.Messages?.FirstOrDefault(
                            x => x.Role == AgentMessageRole.User && x.MessageId == clientMessageId);
                        if (existingUser != null)
                        {
                            if (!string.Equals(
                                existingUser.Content?.Trim(), message.Trim(), StringComparison.Ordinal)
                                || !SameAttachments(existingUser.Attachments, messageAttachments))
                                return new AgentChatResponse
                                {
                                    Success = false,
                                    ConversationId = existingConversation.ConversationId,
                                    ClientMessageId = clientMessageId,
                                    PendingRequestId = existingUser.RequestId,
                                    Response = "clientMessageId was already used for a different message.",
                                    ErrorMessage = "Idempotency keys cannot be reused with a different payload."
                                };
                            var existingAgent = existingConversation.Messages.FirstOrDefault(
                                x => x.Role == AgentMessageRole.Agent
                                    && x.RequestId == existingUser.RequestId);
                            if (existingAgent != null)
                                return new AgentChatResponse
                                {
                                    Success = string.Equals(
                                        existingAgent.DeliveryStatus,
                                        "completed",
                                        StringComparison.OrdinalIgnoreCase),
                                    ConversationId = existingConversation.ConversationId,
                                    ClientMessageId = clientMessageId,
                                    PendingRequestId = existingUser.RequestId,
                                    AcceptedMessageId = existingUser.MessageId,
                                    Response = existingAgent.Content,
                                    ScriptsExecuted = existingAgent.ScriptResults
                                        ?? new List<AgentScriptResult>(),
                                    ErrorMessage = string.Equals(
                                        existingAgent.DeliveryStatus,
                                        "completed",
                                        StringComparison.OrdinalIgnoreCase)
                                            ? null
                                            : $"Run ended with status {existingAgent.DeliveryStatus}."
                                };
                            return new AgentChatResponse
                            {
                                Success = false,
                                ConversationId = existingConversation.ConversationId,
                                ClientMessageId = clientMessageId,
                                PendingRequestId = existingUser.RequestId,
                                AcceptedMessageId = existingUser.MessageId,
                                Response = "This message was already accepted, but its run receipt is unavailable.",
                                ErrorMessage = "Refusing to execute a duplicate idempotency key."
                            };
                        }
                    }
                }

                // Same-conversation input while work is active is ordered steering, not a second
                // concurrent brain that shares and resets the same provider session.
                if (activeRunByConversation.TryGetValue(conversationId, out var activeRequestId))
                {
                    // A fired task has its own permission, and a research run its own tools, so neither is ever
                    // mixed into someone else's run.
                    if (firedTask != null || toolProfile != KliveAgentToolProfile.Full)
                        return new AgentChatResponse
                        {
                            Success = false, ConversationId = conversationId, ConversationBusy = true,
                            Response = "Another run is working in this conversation.", ErrorMessage = "Conversation busy."
                        };
                    if (messageAttachments?.Count > 0)
                        return new AgentChatResponse
                        {
                            Success = false, ConversationId = conversationId,
                            Response = "Wait for the active run to finish before sending attachments.",
                            ErrorMessage = "Attachments cannot be added to steering."
                        };
                    var steered = await SteerPendingApiResponseCoreAsync(
                        activeRequestId, message, senderName, clientMessageId);
                    if (steered.Accepted && pendingApiResponses.TryGetValue(activeRequestId, out var active))
                        return PendingReceipt(active, wasSteering: true, acceptedMessageId: steered.MessageId);
                }

                int resumeCount = NextResumeCount(resumedFrom);
                bool resumesAfterShutdown = allowAutoResume && resumeCount < MaxAutoResumes
                    && await GetBoolOmniSetting("KliveAgent_AutoResumeInterruptedRuns", defaultValue: true);
                var serviceToken = cancellationToken.Token;
                var pending = new AgentPendingChatResponse
                {
                    ConversationId = conversationId,
                    ClientMessageId = clientMessageId,
                    UserMessage = message,
                    Attachments = messageAttachments?.ToList() ?? new(),
                    SenderName = senderName ?? "API",
                    ToolProfile = toolProfile,
                    Response = string.Empty,
                    CancellationSource = CancellationTokenSource.CreateLinkedTokenSource(serviceToken),
                    Control = new AgentChatRunControl
                    {
                        ServiceToken = serviceToken, ResumesAfterShutdown = resumesAfterShutdown,
                        // A continuation keeps the notes of the run it continues.
                        Ledger = resumedFrom?.Ledger?.Copy() ?? new AgentRunLedger(),
                        ReadOutside = messageAttachments is { Count: > 0 } || resumedFrom != null && ContinuesOutsideText(resumedFrom),
                        FiredTask = firedTask,
                    },
                    Ledger = resumedFrom?.Ledger?.Copy(),
                    ResumedFromRequestId = resumedFrom?.RequestId,
                    ResumeCount = resumeCount,
                    Background = background,
                    AutoResumeAllowed = resumesAfterShutdown,
                };

                pendingApiResponses[pending.RequestId] = pending;
                activeRunByConversation[conversationId] = pending.RequestId;
                if (idempotencyKey != null) runByClientMessage[idempotencyKey] = pending.RequestId;

                var conversation = conversations.GetOrAdd(conversationId, _ => new AgentConversation
                {
                    ConversationId = conversationId,
                    SourceChannel = sourceChannel
                });
                string acceptedMessageId = null;
                try
                {
                    // Both the visible user turn and its run receipt are the acknowledgement
                    // boundary. Do not launch or return 202 until both writes have completed.
                    acceptedMessageId = await RecordAcceptedUserMessageAsync(
                        conversation, pending.RequestId, message, senderName,
                        messageId: clientMessageId, attachments: messageAttachments);
                    await PersistRunAsync(pending);
                }
                catch (Exception ex)
                {
                    pending.Status = AgentTaskStatus.Failed;
                    pending.CompletedAt = DateTime.UtcNow;
                    pending.ErrorMessage = "Could not durably accept the run: " + ex.Message;
                    pending.FinalResponse = new AgentChatResponse
                    {
                        Success = false,
                        ConversationId = conversationId,
                        PendingRequestId = pending.RequestId,
                        Response = "I could not safely save this request, so I did not start it.",
                        ErrorMessage = pending.ErrorMessage
                    };
                    activeRunByConversation.TryRemove(conversationId, out _);
                    pendingApiResponses.TryRemove(pending.RequestId, out _);
                    if (idempotencyKey != null) runByClientMessage.TryRemove(idempotencyKey, out _);
                    try { pending.CancellationSource.Dispose(); } catch { }
                    await CompleteConversationTurnAsync(
                        conversation, pending.RequestId, pending.FinalResponse, "failed");
                    return pending.FinalResponse;
                }

                var runToken = pending.CancellationSource.Token;
                long runGeneration = Volatile.Read(ref serviceGeneration);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var response = await HandleIncomingMessage(
                            message,
                            sourceChannel,
                            conversationId,
                            senderName,
                            onProgress: update =>
                            {
                                lock (pending)
                                {
                                    if (update.Text != null) pending.Response = update.Text;
                                    if (update.Scripts != null)
                                        pending.ScriptsExecuted = new List<AgentScriptResult>(update.Scripts);
                                    pending.Iteration = update.Iteration;
                                    pending.Phase = update.Phase;
                                    pending.StatusNote = update.StatusNote;
                                    pending.PromptTokens = update.PromptTokens;
                                    pending.CompletionTokens = update.CompletionTokens;
                                    if (update.NewActivity != null)
                                        pending.Activity = new List<AgentActivityEvent>(pending.Activity) { update.NewActivity };
                                    if (update.Approval != null)
                                        pending.PendingApproval = update.Approval.Status == "pending" ? update.Approval : null;
                                    if (!string.IsNullOrWhiteSpace(update.ComputerContainerId))
                                        pending.ComputerContainerId = update.ComputerContainerId;
                                    if (update.Ledger != null) pending.Ledger = update.Ledger;
                                    TouchRunLocked(pending);
                                    if (update.Frame != null)
                                    {
                                        pending.LatestFrame = Convert.ToBase64String(update.Frame);
                                        pending.LatestFrameSequence = pending.Sequence;
                                    }
                                }
                                ScheduleRunPersist(pending, 0, runGeneration);
                            },
                            cancellationToken: runToken,
                            requestId: pending.RequestId,
                            messageAlreadyRecorded: true,
                            runControl: pending.Control,
                            expectedServiceGeneration: runGeneration,
                            messageAttachments: pending.Attachments,
                            background: background,
                            toolProfile: toolProfile,
                            onSteeringApplied: steering =>
                            {
                                lock (pending)
                                {
                                    steering.Status = "applied";
                                    steering.AppliedAt = DateTime.UtcNow;
                                    TouchRunLocked(pending);
                                }
                                ScheduleRunPersist(pending, 0, runGeneration);
                            });

                        response.PendingRequestId = pending.RequestId;
                        response.ClientMessageId = pending.ClientMessageId;
                        lock (pending)
                        {
                            pending.FinalResponse = response;
                            pending.Phase = "final";
                            pending.Outcome = response.Outcome;
                            pending.Status = !runToken.IsCancellationRequested
                                ? RunStatusFor(response)
                                : MarkStopped(pending);
                            pending.ErrorMessage = response.Success ? null : response.ErrorMessage;
                            TouchRunLocked(pending);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        lock (pending)
                        {
                            pending.Status = MarkStopped(pending);
                            pending.ErrorMessage = pending.Status == AgentTaskStatus.Interrupted
                                ? "Interrupted by a KliveAgent restart or shutdown." : "Run was stopped.";
                            string closing = KliveAgentBrain.DescribeStop(pending.Control?.StopReason,
                                pending.Control?.StopDetail, pending.StatusNote ?? "",
                                DateTime.UtcNow - pending.CreatedAt, !string.IsNullOrWhiteSpace(pending.Response),
                                resumes: pending.AutoResumePending);
                            pending.FinalResponse = new AgentChatResponse
                            {
                                Success = false,
                                ConversationId = conversationId,
                                PendingRequestId = pending.RequestId,
                                Response = string.IsNullOrWhiteSpace(pending.Response)
                                    ? closing
                                    : pending.Response + "\n\n" + closing,
                                ErrorMessage = pending.ErrorMessage
                            };
                            TouchRunLocked(pending);
                        }
                        if (runGeneration == Volatile.Read(ref serviceGeneration))
                            await CompleteConversationTurnAsync(conversation, pending.RequestId, pending.FinalResponse,
                                pending.Status == AgentTaskStatus.Interrupted ? "interrupted" : "cancelled");
                    }
                    catch (Exception ex)
                    {
                        lock (pending)
                        {
                            pending.Status = AgentTaskStatus.Failed;
                            pending.ErrorMessage = ex.Message;
                            pending.FinalResponse = new AgentChatResponse
                            {
                                Success = false,
                                ConversationId = conversationId,
                                PendingRequestId = pending.RequestId,
                                Response = "KliveAgent failed while completing the request.",
                                ErrorMessage = ex.ToString()
                            };
                            TouchRunLocked(pending);
                        }
                        if (runGeneration == Volatile.Read(ref serviceGeneration))
                            await CompleteConversationTurnAsync(
                                conversation, pending.RequestId, pending.FinalResponse, "failed");
                    }
                    finally
                    {
                        pending.Control?.Seal();
                        lock (pending)
                        {
                            foreach (var steering in pending.SteeringMessages.Where(x => x.Status == "queued"))
                                steering.Status = "rejected";
                            pending.CompletedAt ??= DateTime.UtcNow;
                            pending.LastProgressAt = DateTime.UtcNow;
                            // The live view's screenshot: a finished run kept it in memory for its 7 days
                            // and every run list and conversation sent it again.
                            pending.LatestFrame = null;
                            TouchRunLocked(pending);
                        }
                        ((ICollection<KeyValuePair<string, string>>)activeRunByConversation)
                            .Remove(new KeyValuePair<string, string>(
                                conversationId, pending.RequestId));
                        if (runGeneration == Volatile.Read(ref serviceGeneration))
                        {
                            try
                            {
                                await PersistRunAsync(pending);
                            }
                            catch (Exception ex)
                            {
                                ScheduleRunPersist(pending);
                                try
                                {
                                    await ServiceLogError(
                                        ex,
                                        $"[KliveAgent] Failed to persist terminal state for run {pending.RequestId}.",
                                        false);
                                }
                                catch { }
                            }
                            try
                            {
                                string notificationBody = pending.FinalResponse?.Response
                                    ?? pending.ErrorMessage
                                    ?? "Run ended without a response.";
                                if (notificationBody.Length > 4000)
                                    notificationBody = notificationBody.Substring(0, 4000) + "...";
                                // Someone watched it finish: the result is already in front of them, so
                                // the record is kept but does not count as unread.
                                bool watched = DateTime.UtcNow - pending.LastObservedAt < WatchedRunWindow;
                                bool interrupted = pending.Status == AgentTaskStatus.Interrupted;
                                // A background run that finished cleanly reported to whoever started it
                                // (Alpha Lab keeps its own record, the scheduler sends its own message):
                                // it is recorded but is not unread news. One that did not finish is.
                                bool quiet = pending.Background && pending.Status == AgentTaskStatus.Completed;
                                await AddNotificationAsync(new AgentNotification
                                {
                                    NotificationId = "run" + pending.RequestId,
                                    Kind = interrupted ? "chat-interrupted" : "chat-completed",
                                    Title = pending.Status == AgentTaskStatus.Completed
                                        ? "KliveAgent finished a conversation"
                                        : interrupted ? "KliveAgent run was interrupted by a restart"
                                        : $"KliveAgent run ended: {pending.Status}",
                                    Body = notificationBody,
                                    ConversationId = pending.ConversationId,
                                    RequestId = pending.RequestId,
                                    ReadAt = watched || quiet ? DateTime.UtcNow : null,
                                });
                                // A run that continues automatically after the restart reports when that
                                // continuation finishes; the interruption itself is not news.
                                if (!watched && !quiet && !pending.AutoResumePending) await NotifyRunFinishedOffSiteAsync(pending);
                            }
                            catch (Exception ex)
                            {
                                try { await ServiceLogError(ex, "[KliveAgent] Failed to persist completion notification.", false); } catch { }
                            }
                        }
                        try { pending.CancellationSource?.Dispose(); } catch { }
                    }
                });

                return PendingReceipt(pending, acceptedMessageId: acceptedMessageId);
            }
            finally
            {
                admissionGate.Release();
            }
        }

        public AgentPendingChatResponse GetPendingApiResponse(string requestId)
        {
            pendingApiResponses.TryGetValue(requestId, out var pendingResponse);
            return pendingResponse == null ? null : SnapshotRun(pendingResponse);
        }

        /// <summary>
        /// Runs a message for another service (OmniTrader's Alpha Lab, the scheduler) as a real run and
        /// waits for its answer.
        ///
        /// Those callers used to call <see cref="HandleIncomingMessage"/> directly: no run record, so no
        /// stall watchdog, no live view on the website, nothing said when the run died, and a conversation
        /// left reading "running" for ever (three Alpha Lab runs between 24 Oct and 6 Nov 2026, each cut by
        /// a restart, and two tool calls that hung for 2 h and 3 h 16 min with nothing watching).
        ///
        /// Automatic continuation after a restart is off here on purpose: both callers already retry what
        /// a restart interrupted (Alpha Lab requeues its papers, a scheduled task fires late), so
        /// continuing as well would do the work twice.
        /// </summary>
        public async Task<AgentChatResponse> RunDurableAsync(string message, string conversationId, string senderName,
            bool background = true, CancellationToken cancellationToken = default,
            AgentSourceChannel sourceChannel = AgentSourceChannel.API, bool allowAutoResume = false,
            AgentScheduledTask? firedTask = null, KliveAgentToolProfile toolProfile = KliveAgentToolProfile.Full)
        {
            var receipt = await QueueIncomingApiMessageAsync(message, conversationId, senderName,
                background: background, allowAutoResume: allowAutoResume, sourceChannel: sourceChannel, firedTask: firedTask,
                toolProfile: toolProfile);
            if (!receipt.IsPending || string.IsNullOrEmpty(receipt.PendingRequestId)) return receipt;
            // A message sent while a run is already working in the conversation steers that run, whose own
            // caller gets its answer. Waiting here too would send the same answer twice (two Discord DMs).
            if (receipt.WasSteering)
                return new AgentChatResponse
                {
                    Success = true, ConversationId = receipt.ConversationId, PendingRequestId = receipt.PendingRequestId,
                    WasSteering = true, AcceptedMessageId = receipt.AcceptedMessageId,
                    Response = "_(Added to the run that's already working; its answer follows.)_",
                };

            string requestId = receipt.PendingRequestId;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!pendingApiResponses.TryGetValue(requestId, out var pending))
                    return new AgentChatResponse
                    {
                        Success = false, ConversationId = receipt.ConversationId, PendingRequestId = requestId,
                        Response = "The run's record is gone, so its result is unknown.",
                        ErrorMessage = "Run record not found.",
                    };
                // A caller waiting on the answer (a Discord DM, which replies with it) is watching the run, so
                // it gets no second "finished" DM. A background run's failure is still news.
                if (!background) pending.LastObservedAt = DateTime.UtcNow;
                AgentChatResponse? final;
                lock (pending) final = pending.CompletedAt != null ? pending.FinalResponse : null;
                if (final != null) return final;
                await Task.Delay(DurableRunPollInterval, cancellationToken);
            }
        }

        internal static TimeSpan DurableRunPollInterval { get; set; } = TimeSpan.FromSeconds(1);

        public async Task<AgentPendingChatResponse?> WaitForPendingApiResponseAsync(string requestId, long afterSequence, int waitMs)
        {
            if (!pendingApiResponses.TryGetValue(requestId, out var pending)) return null;
            pending.LastObservedAt = DateTime.UtcNow;
            await pending.WaitForChangeAsync(afterSequence, waitMs, cancellationToken.Token);
            pending.LastObservedAt = DateTime.UtcNow;
            // The client keeps its last frame when the field is absent, so only ship a new one.
            return SnapshotRun(pending, includeFrame: afterSequence <= 0 || pending.LatestFrameSequence > afterSequence);
        }

        public List<AgentPendingChatResponse> GetPendingApiResponses(
            string conversationId = null, bool includeCompleted = true)
        {
            return pendingApiResponses.Values
                .Where(r => (string.IsNullOrEmpty(conversationId)
                        || string.Equals(r.ConversationId, conversationId, StringComparison.OrdinalIgnoreCase))
                    && (includeCompleted || r.CompletedAt == null))
                .OrderByDescending(r => r.CreatedAt)
                // Only a run still working has a live view to pick up.
                .Select(r => SnapshotRun(r, includeFrame: r.CompletedAt == null))
                .ToList();
        }

        public AgentPendingChatResponse GetLatestConversationRun(string conversationId)
        {
            if (string.IsNullOrWhiteSpace(conversationId)) return null;
            return GetPendingApiResponses(conversationId).FirstOrDefault();
        }

        public async Task<AgentSteeringResult> SteerPendingApiResponseAsync(
            string requestId,
            string message,
            string senderName = null,
            string clientMessageId = null)
        {
            if (!pendingApiResponses.TryGetValue(requestId ?? string.Empty, out var pending))
                return await SteerPendingApiResponseCoreAsync(
                    requestId, message, senderName, clientMessageId);

            var gate = conversationAdmissionGates.GetOrAdd(
                pending.ConversationId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                return await SteerPendingApiResponseCoreAsync(
                    requestId, message, senderName, clientMessageId);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<AgentSteeringResult> SteerPendingApiResponseCoreAsync(
            string requestId,
            string message,
            string senderName,
            string clientMessageId)
        {
            if (string.IsNullOrWhiteSpace(requestId) || string.IsNullOrWhiteSpace(message))
                return new AgentSteeringResult
                {
                    Accepted = false,
                    Reason = "requestId and message are required."
                };
            if (!IsSafeIdentifier(requestId)
                || (!string.IsNullOrWhiteSpace(clientMessageId) && !IsSafeIdentifier(clientMessageId)))
                return new AgentSteeringResult
                {
                    Accepted = false,
                    RequestId = requestId,
                    Reason = "Invalid requestId or clientMessageId."
                };
            if (!pendingApiResponses.TryGetValue(requestId, out var pending) || pending.CompletedAt != null)
                return new AgentSteeringResult
                {
                    Accepted = false,
                    RequestId = requestId,
                    Reason = "Run is not active."
                };

            string key = ClientMessageKey(pending.ConversationId, clientMessageId);
            if (key != null && runByClientMessage.TryGetValue(key, out var known))
            {
                var existing = pending.SteeringMessages.FirstOrDefault(x => x.ClientMessageId == clientMessageId);
                bool sameSteering = known == requestId
                    && existing != null
                    && string.Equals(existing.Message, message.Trim(), StringComparison.Ordinal);
                return new AgentSteeringResult
                {
                    Accepted = sameSteering,
                    RequestId = known,
                    ConversationId = pending.ConversationId,
                    MessageId = existing?.MessageId,
                    Reason = sameSteering
                        ? "Already accepted."
                        : existing == null
                            ? "clientMessageId belongs to the original turn or another run."
                            : "clientMessageId was already used with different guidance."
                };
            }

            var steering = new AgentSteeringMessage
            {
                MessageId = clientMessageId ?? Guid.NewGuid().ToString("N"),
                Message = message.Trim(),
                SenderName = senderName ?? "API",
                ClientMessageId = clientMessageId
            };
            if (pending.Control == null || !pending.Control.TryReserve(steering))
                return new AgentSteeringResult
                {
                    Accepted = false,
                    RequestId = requestId,
                    ConversationId = pending.ConversationId,
                    Reason = "Run is finalizing; send this as the next turn."
                };
            // Its continuation is shown the message even when a restart comes before this run reads it.
            if (!V2Engine.IsKlives(steering.SenderName)) pending.Control.ReadOutside = true;

            AgentConversation conversation = null;
            try
            {
                lock (pending)
                {
                    pending.SteeringMessages = new List<AgentSteeringMessage>(pending.SteeringMessages)
                        { steering };
                    TouchRunLocked(pending);
                }

                conversations.TryGetValue(pending.ConversationId, out conversation);
                if (conversation != null)
                    await RecordAcceptedUserMessageAsync(
                        conversation, requestId, steering.Message, steering.SenderName, steering.MessageId);
                await PersistRunAsync(pending);

                if (!pending.Control.Commit(steering))
                {
                    await RejectPersistedSteeringAsync(pending, conversation, steering, "cancelled");
                    return new AgentSteeringResult
                    {
                        Accepted = false,
                        RequestId = requestId,
                        ConversationId = pending.ConversationId,
                        MessageId = steering.MessageId,
                        Reason = "Run stopped while the guidance was being saved."
                    };
                }
                if (key != null) runByClientMessage[key] = requestId;
            }
            catch (Exception ex)
            {
                pending.Control?.Reject(steering);
                await RejectPersistedSteeringAsync(pending, conversation, steering, "failed");
                return new AgentSteeringResult
                {
                    Accepted = false,
                    RequestId = requestId,
                    ConversationId = pending.ConversationId,
                    MessageId = steering.MessageId,
                    Reason = "Guidance was not accepted because it could not be saved: " + ex.Message
                };
            }

            return new AgentSteeringResult
            {
                Accepted = true,
                RequestId = requestId,
                ConversationId = pending.ConversationId,
                MessageId = steering.MessageId
            };
        }

        private async Task RejectPersistedSteeringAsync(
            AgentPendingChatResponse pending,
            AgentConversation conversation,
            AgentSteeringMessage steering,
            string deliveryStatus)
        {
            lock (pending)
            {
                steering.Status = "rejected";
                TouchRunLocked(pending);
            }
            if (conversation != null)
            {
                lock (ConversationSync(conversation.ConversationId))
                {
                    var message = conversation.Messages?.FirstOrDefault(
                        x => x.MessageId == steering.MessageId);
                    if (message != null) message.DeliveryStatus = deliveryStatus;
                    conversation.LastUpdated = DateTime.UtcNow;
                }
                await PersistConversationAsync(conversation);
            }
            try { await PersistRunAsync(pending); } catch { }
        }

        /// <summary>Manually stop a running message (the website's Stop button). Cancels the per-run
        /// token, which unwinds the LLM call, the agent loop, and any running script; the run then
        /// resolves to a truthful partial answer. Returns false if no such running request exists.</summary>
        public bool CancelPendingApiResponse(string requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId)) return false;
            if (!pendingApiResponses.TryGetValue(requestId, out var pending)) return false;
            if (pending.CompletedAt != null) return false;
            pending.Control?.RecordStop(AgentChatRunControl.StopReasonUser);
            pending.Control?.Seal();
            try { pending.CancellationSource?.Cancel(); } catch { }
            lock (pending)
            {
                pending.StatusNote = "Stop requested...";
                TouchRunLocked(pending);
            }
            ScheduleRunPersist(pending);
            return true;
        }

        /// <summary>Resolve a pending computer-use approval (the website's Approve/Deny buttons). Forwards to
        /// HostControlManager's ApprovalBroker, which unblocks the waiting action. Returns false if no such
        /// approval is pending.</summary>
        public async Task<bool> SubmitApprovalAsync(string approvalId, bool approved)
        {
            if (string.IsNullOrWhiteSpace(approvalId)) return false;
            var hcms = await GetServicesByType<Omnipotent.Services.HostControl.HostControlManager>();
            if (hcms == null || hcms.Length == 0) return false;
            return ((Omnipotent.Services.HostControl.HostControlManager)hcms[0]).Approvals.SubmitDecision(approvalId, approved);
        }

        // ── Stall watchdog + pending-response eviction ──
        // A run is "hung" only when it produces ZERO progress (no LLM reply, token, iteration, or script
        // result) for a long, configurable window — NOT merely because it is slow. This lets genuinely
        // long tasks run while still guaranteeing nothing blocks forever. The same loop evicts completed
        // pending entries after a generous window so the in-memory dict can't grow unbounded.
        private static readonly TimeSpan PendingRetentionWindow = TimeSpan.FromDays(7);

        /// <summary>
        /// Stops a run the stall watchdog has given up on, exactly as a manual Stop does: the reason is
        /// recorded first, steering intake is sealed, then the token is cancelled. Without the seal, a
        /// "??" sent to a run that was still unwinding was accepted as steering and silently dropped
        /// when the run ended, instead of starting a fresh run. Returns the "(last activity: …)" suffix.
        /// </summary>
        internal static string StopStalledRun(AgentPendingChatResponse pending, double stallMinutes)
        {
            string lastActivity = string.IsNullOrWhiteSpace(pending.StatusNote)
                ? "" : $" (last activity: {pending.StatusNote.Trim().Trim('_').TrimStart('…')})";
            pending.Control?.RecordStop(AgentChatRunControl.StopReasonStall,
                $"no progress for {stallMinutes:0} minutes{lastActivity}");
            pending.Control?.Seal();
            try { pending.CancellationSource?.Cancel(); } catch { }
            return lastActivity;
        }

        private async Task RunPendingRunWatchdogAsync(CancellationToken serviceToken)
        {
            DateTime lastNotificationPrune = DateTime.UtcNow;
            while (!serviceToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), serviceToken);

                    if (DateTime.UtcNow - lastNotificationPrune >= NotificationPruneInterval)
                    {
                        lastNotificationPrune = DateTime.UtcNow;
                        var expired = TakeExpiredNotifications(lastNotificationPrune);
                        if (expired.Count > 0) await DeleteNotificationFilesAsync(expired);
                    }

                    double stallMinutes = await GetIntOmniSetting("KliveAgent_StallTimeoutMinutes", 5);
                    if (stallMinutes < 1) stallMinutes = 1;
                    var stallWindow = TimeSpan.FromMinutes(stallMinutes);
                    var now = DateTime.UtcNow;

                    foreach (var kvp in pendingApiResponses)
                    {
                        var pending = kvp.Value;

                        // Running but silent for too long → treat as hung, cancel it. A turn parked in
                        // the shared AIRouter queue is waiting for one of three slots, not wedged; the
                        // queue reports progress itself, and this check is the backstop if it cannot.
                        if (pending.CompletedAt == null
                            && pending.CancellationSource != null
                            && !pending.CancellationSource.IsCancellationRequested
                            && now - pending.LastProgressAt > stallWindow
                            && !Omnipotent.Services.KliveLLM.KliveLLM.AIRouterHasQueuedWork(
                                "kliveagent-" + pending.ConversationId + "#"))
                        {
                            string lastActivity = StopStalledRun(pending, stallMinutes);
                            try { await ServiceLog($"[KliveAgent] Stall watchdog cancelled run {kvp.Key} after {stallMinutes:0}min of no progress{lastActivity}."); } catch { }
                        }

                        // Completed long ago → evict (durable record lives in the persisted conversation).
                        if (pending.CompletedAt != null && now - pending.CompletedAt.Value > PendingRetentionWindow)
                        {
                            if (pendingApiResponses.TryRemove(kvp.Key, out var removed))
                            {
                                RemoveClientMessageIndex(
                                    ClientMessageKey(removed.ConversationId, removed.ClientMessageId),
                                    removed.RequestId);
                                foreach (var steering in removed.SteeringMessages)
                                    RemoveClientMessageIndex(
                                        ClientMessageKey(removed.ConversationId, steering.ClientMessageId),
                                        removed.RequestId);
                                runPersistGates.TryRemove(removed.RequestId, out _);
                                string runPath = Path.Combine(
                                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentChatRunsDirectory),
                                    removed.RequestId + ".json");
                                try { await GetDataHandler().DeleteFile(runPath); }
                                catch (Exception ex)
                                {
                                    try
                                    {
                                        await ServiceLogError(
                                            ex,
                                            $"[KliveAgent] Could not remove expired run {removed.RequestId}.",
                                            false);
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (serviceToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    try { await ServiceLogError(ex, "[KliveAgent] Pending-run watchdog iteration failed (non-fatal)."); } catch { }
                }
            }
        }

        private async Task<string> HandleDiscordDM(string message, string channelId, ulong authorDiscordId)
        {
            // Defense-in-depth: KliveAgent is gated to Klives over Discord at the KliveBotDiscord
            // boundary too, but never trust a single gate for a service this powerful.
            if (authorDiscordId != OmniPaths.KlivesDiscordAccountID)
            {
                return "Nice try. KliveAgent only takes orders from Klives.";
            }

            // Through the run queue like the website, not straight into HandleIncomingMessage: a DM run gets a
            // run record, Stop, the stall watchdog and the live view, and survives a restart (it resumes,
            // and Klives gets the result by DM like any unwatched run).
            var conversationId = $"discord-{channelId}";
            var response = await RunDurableAsync(message, conversationId, "Klives", background: false,
                sourceChannel: AgentSourceChannel.Discord, allowAutoResume: true);
            return FitDiscordReply(response.Response, conversationId);
        }

        /// <summary>The bot sends the reply and a processing-time line as one message, and Discord refuses
        /// anything over 2,000 characters.</summary>
        internal const int DiscordReplyMaxChars = 1800;

        /// <summary>The reply as it fits in one Discord message: a longer one is cut and ends with a link to
        /// the conversation, which holds all of it.</summary>
        internal static string FitDiscordReply(string reply, string conversationId)
        {
            if (reply == null || reply.Length <= DiscordReplyMaxChars) return reply;
            string ending = $"…\n\nThe full reply is here: {ConversationLink(conversationId)}";
            const string closeFence = "\n```";
            int keep = Math.Max(0, DiscordReplyMaxChars - ending.Length - closeFence.Length);
            if (keep > 0 && char.IsHighSurrogate(reply[keep - 1])) keep--;
            string text = reply[..keep].TrimEnd();
            // Cut inside a code block, the link would be shown as code and not be clickable.
            if (Regex.Matches(text, "```").Count % 2 == 1) text += closeFence;
            return text + ending;
        }

        // ── Conversation Management ──

        public static bool IsSafeIdentifier(string value) =>
            !string.IsNullOrWhiteSpace(value) && SafeId.IsMatch(value);

        private static AgentChatResponse InvalidIdentifierResponse(string field, string value) => new()
        {
            Success = false,
            Response = $"{field} is invalid.",
            ErrorMessage = $"{field} must be 1-128 ASCII letters, numbers, underscores, or hyphens."
        };

        private static string ClientMessageKey(string conversationId, string clientMessageId) =>
            string.IsNullOrWhiteSpace(clientMessageId) ? null : conversationId + ":" + clientMessageId;

        private void RemoveClientMessageIndex(string key, string requestId)
        {
            if (key == null) return;
            ((ICollection<KeyValuePair<string, string>>)runByClientMessage)
                .Remove(new KeyValuePair<string, string>(key, requestId));
        }

        private static AgentChatResponse PendingReceipt(
            AgentPendingChatResponse pending,
            bool wasSteering = false,
            string acceptedMessageId = null)
        {
            if (pending.CompletedAt != null && pending.FinalResponse != null)
            {
                var receipt = pending.FinalResponse.ShallowCopy();
                receipt.ConversationId = pending.ConversationId;
                receipt.ClientMessageId = pending.ClientMessageId;
                receipt.ScriptsExecuted = receipt.ScriptsExecuted == null
                    ? new List<AgentScriptResult>()
                    : new List<AgentScriptResult>(receipt.ScriptsExecuted);
                receipt.IsPending = false;
                receipt.PendingRequestId = pending.RequestId;
                receipt.WasSteering = wasSteering;
                receipt.AcceptedMessageId = acceptedMessageId;
                return receipt;
            }

            return new AgentChatResponse
            {
                Success = true,
                ConversationId = pending.ConversationId,
                ClientMessageId = pending.ClientMessageId,
                Response = pending.Response ?? string.Empty,
                IsPending = true,
                PendingRequestId = pending.RequestId,
                WasSteering = wasSteering,
                AcceptedMessageId = acceptedMessageId
            };
        }

        private object ConversationSync(string conversationId) =>
            conversations.TryGetValue(conversationId, out var conversation)
                ? conversation.SyncRoot
                : conversationSyncs.GetOrAdd(conversationId, _ => new object());

        private async Task<string> RecordAcceptedUserMessageAsync(
            AgentConversation conversation,
            string requestId,
            string message,
            string senderName,
            string messageId = null,
            IReadOnlyList<AgentAttachment>? attachments = null)
        {
            messageId ??= Guid.NewGuid().ToString("N");
            lock (ConversationSync(conversation.ConversationId))
            {
                conversation.Messages ??= new List<AgentMessage>();
                if (!conversation.Messages.Any(x => x.MessageId == messageId))
                {
                    conversation.Messages.Add(new AgentMessage
                    {
                        MessageId = messageId,
                        RequestId = requestId,
                        Role = AgentMessageRole.User,
                        Content = message,
                        Attachments = attachments?.ToList() ?? new(),
                        SenderName = senderName,
                        Timestamp = DateTime.UtcNow,
                        DeliveryStatus = "running"
                    });
                    conversation.LastUpdated = DateTime.UtcNow;
                }
            }
            if (!await PersistConversationAsync(conversation))
                throw new IOException("The accepted chat message could not be persisted.");
            return messageId;
        }

        private async Task CompleteConversationTurnAsync(
            AgentConversation conversation,
            string requestId,
            AgentChatResponse response,
            string deliveryStatus)
        {
            lock (ConversationSync(conversation.ConversationId))
                ApplyTurnCompletionLocked(conversation, requestId, response, deliveryStatus, DateTime.UtcNow);
            await PersistConversationAsync(conversation);
        }

        /// <summary>Writes a turn's end into the conversation (caller holds its lock): the turn's user
        /// messages take <paramref name="deliveryStatus"/>, and the agent reply is added or brought up to date.
        /// <paramref name="at"/> stamps a new reply and the conversation.</summary>
        private static void ApplyTurnCompletionLocked(
            AgentConversation conversation,
            string requestId,
            AgentChatResponse response,
            string deliveryStatus,
            DateTime at)
        {
            conversation.Messages ??= new List<AgentMessage>();
            foreach (var userMessage in conversation.Messages.Where(x =>
                x.Role == AgentMessageRole.User && x.RequestId == requestId
                && !string.Equals(x.DeliveryStatus, "rejected", StringComparison.OrdinalIgnoreCase)))
                userMessage.DeliveryStatus = deliveryStatus;

            var agentMessage = conversation.Messages.FirstOrDefault(x =>
                x.Role == AgentMessageRole.Agent && x.RequestId == requestId);
            if (agentMessage == null)
            {
                conversation.Messages.Add(new AgentMessage
                {
                    RequestId = requestId,
                    Role = AgentMessageRole.Agent,
                    Content = response?.Response ?? "KliveAgent ended without a response.",
                    ScriptResults = response?.ScriptsExecuted?.Count > 0
                        ? new List<AgentScriptResult>(response.ScriptsExecuted)
                        : null,
                    Timestamp = at,
                    DeliveryStatus = deliveryStatus,
                    Outcome = response?.Outcome,
                });
            }
            else
            {
                // The durable run is authoritative during restart reconciliation.
                agentMessage.Content = response?.Response
                    ?? agentMessage.Content
                    ?? "KliveAgent ended without a response.";
                agentMessage.ScriptResults = response?.ScriptsExecuted?.Count > 0
                    ? new List<AgentScriptResult>(response.ScriptsExecuted)
                    : agentMessage.ScriptResults;
                agentMessage.DeliveryStatus = deliveryStatus;
                agentMessage.Outcome = response?.Outcome ?? agentMessage.Outcome;
            }
            if (conversation.LastUpdated < at) conversation.LastUpdated = at;
        }

        private static void TouchRunLocked(AgentPendingChatResponse pending)
        {
            pending.LastProgressAt = DateTime.UtcNow;
            pending.UpdatedAt = DateTime.UtcNow;
            pending.AdvanceRevision();
        }

        /// <summary>Terminal status for a run whose token was cancelled (caller holds its lock). One cut
        /// off by the service stopping or restarting is Interrupted, and flagged so the next start
        /// continues it; anything else was stopped on purpose (Klives or the stall watchdog).</summary>
        internal static AgentTaskStatus MarkStopped(AgentPendingChatResponse run)
        {
            run.StopReason = run.Control?.StopReason;
            if (run.StopReason != AgentChatRunControl.StopReasonShutdown) return AgentTaskStatus.Cancelled;
            run.AutoResumePending = run.Control?.ResumesAfterShutdown ?? false;
            return AgentTaskStatus.Interrupted;
        }

        private static bool SameAttachments(IEnumerable<AgentAttachment>? left, IEnumerable<AgentAttachment>? right) =>
            (left ?? []).Select(x => x.Id).SequenceEqual((right ?? []).Select(x => x.Id), StringComparer.Ordinal);

        private static AgentPendingChatResponse SnapshotRun(AgentPendingChatResponse source) =>
            SnapshotRun(source, includeFrame: true);

        internal static AgentPendingChatResponse SnapshotRun(
            AgentPendingChatResponse source, bool includeFrame)
        {
            lock (source)
            {
                return new AgentPendingChatResponse
                {
                    RequestId = source.RequestId,
                    ConversationId = source.ConversationId,
                    ClientMessageId = source.ClientMessageId,
                    Status = source.Status,
                    Outcome = source.Outcome,
                    UserMessage = source.UserMessage,
                    Attachments = source.Attachments?.ToList() ?? new(),
                    SenderName = source.SenderName,
                    ToolProfile = source.ToolProfile,
                    Response = source.Response,
                    ScriptsExecuted = source.ScriptsExecuted == null
                        ? new List<AgentScriptResult>()
                        : new List<AgentScriptResult>(source.ScriptsExecuted),
                    Iteration = source.Iteration,
                    Phase = source.Phase,
                    StatusNote = source.StatusNote,
                    PromptTokens = source.PromptTokens,
                    CompletionTokens = source.CompletionTokens,
                    Activity = source.Activity == null
                        ? new List<AgentActivityEvent>()
                        : new List<AgentActivityEvent>(source.Activity),
                    SteeringMessages = source.SteeringMessages == null
                        ? new List<AgentSteeringMessage>()
                        : source.SteeringMessages.Select(CloneSteeringMessage).ToList(),
                    LatestFrame = includeFrame ? source.LatestFrame : null,
                    PendingApproval = source.PendingApproval,
                    FinalResponse = source.FinalResponse,
                    CreatedAt = source.CreatedAt,
                    CompletedAt = source.CompletedAt,
                    UpdatedAt = source.UpdatedAt,
                    Sequence = source.Sequence,
                    ErrorMessage = source.ErrorMessage,
                    LastProgressAt = source.LastProgressAt,
                    StopReason = source.StopReason,
                    ComputerContainerId = source.ComputerContainerId,
                    ResumedFromRequestId = source.ResumedFromRequestId,
                    ResumeCount = source.ResumeCount,
                    AutoResumePending = source.AutoResumePending,
                    AutoResumeAllowed = source.AutoResumeAllowed,
                    Background = source.Background,
                    Ledger = source.Ledger,
                    ReadOutside = source.ReadOutside,
                    LastObservedAt = source.LastObservedAt
                };
            }
        }

        private static AgentSteeringMessage CloneSteeringMessage(AgentSteeringMessage source) => new()
        {
            MessageId = source.MessageId,
            Message = source.Message,
            SenderName = source.SenderName,
            ClientMessageId = source.ClientMessageId,
            CreatedAt = source.CreatedAt,
            AppliedAt = source.AppliedAt,
            Status = source.Status
        };

        private void ScheduleRunPersist(
            AgentPendingChatResponse pending,
            int retryAttempt = 0,
            long? originatingGeneration = null)
        {
            if (!scheduledRunPersists.TryAdd(pending.RequestId, 0)) return;
            long generation = originatingGeneration ?? Volatile.Read(ref serviceGeneration);
            _ = Task.Run(async () =>
            {
                long persistedSequence = 0;
                bool persisted = false;
                try
                {
                    await Task.Delay(750);
                    if (generation != Volatile.Read(ref serviceGeneration)) return;
                    lock (pending) persistedSequence = pending.Sequence;
                    await PersistRunAsync(pending);
                    persisted = true;
                }
                catch (Exception ex)
                {
                    try { await ServiceLogError(ex, "[KliveAgent] Failed to persist live run progress.", false); } catch { }
                }
                finally
                {
                    scheduledRunPersists.TryRemove(pending.RequestId, out _);
                    if (generation == Volatile.Read(ref serviceGeneration))
                    {
                        if (persisted && pending.Sequence > persistedSequence)
                            ScheduleRunPersist(pending, 0, generation);
                        else if (!persisted && retryAttempt < 5)
                            ScheduleRunPersist(pending, retryAttempt + 1, generation);
                    }
                }
            });
        }

        private async Task PersistRunAsync(AgentPendingChatResponse pending)
        {
            var gate = runPersistGates.GetOrAdd(
                pending.RequestId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                // Snapshot only after entering the write gate. A delayed older caller therefore
                // serializes current state instead of overwriting a newer snapshot.
                var snapshot = SnapshotRun(pending, includeFrame: false);
                var path = Path.Combine(
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentChatRunsDirectory),
                    snapshot.RequestId + ".json");
                await GetDataHandler().SerialiseObjectToFile(path, snapshot);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task LoadChatRunsAsync()
        {
            var dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentChatRunsDirectory);
            if (!Directory.Exists(dir)) return;

            int loaded = 0;
            int interrupted = 0;
            var changedConversations = new Dictionary<string, AgentConversation>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var run = await GetDataHandler()
                        .ReadAndDeserialiseDataFromFile<AgentPendingChatResponse>(file);
                    if (run == null || !IsSafeIdentifier(run.RequestId)
                        || !IsSafeIdentifier(run.ConversationId))
                        continue;

                    run.Activity ??= new List<AgentActivityEvent>();
                    run.ScriptsExecuted ??= new List<AgentScriptResult>();
                    run.SteeringMessages ??= new List<AgentSteeringMessage>();
                    run.LastProgressAt = run.UpdatedAt == default ? run.CreatedAt : run.UpdatedAt;
                    DateTime lastActivity = run.LastProgressAt;

                    bool wasRunning = run.CompletedAt == null || run.Status == AgentTaskStatus.Running;
                    AgentMessage recoveredAgentMessage = null;
                    if (wasRunning && conversations.TryGetValue(run.ConversationId, out var recoveredConversation))
                    {
                        lock (ConversationSync(run.ConversationId))
                        {
                            recoveredAgentMessage = recoveredConversation.Messages?.FirstOrDefault(x =>
                                x.Role == AgentMessageRole.Agent && x.RequestId == run.RequestId
                                && !string.Equals(
                                    x.DeliveryStatus, "running", StringComparison.OrdinalIgnoreCase));
                        }
                    }
                    if (wasRunning && recoveredAgentMessage != null)
                    {
                        // The conversation commit won the crash race but the terminal run snapshot
                        // did not. Recover it instead of falsely reporting completed work as interrupted.
                        run.Status = recoveredAgentMessage.DeliveryStatus?.ToLowerInvariant() switch
                        {
                            "cancelled" => AgentTaskStatus.Cancelled,
                            "failed" => AgentTaskStatus.Failed,
                            "interrupted" => AgentTaskStatus.Interrupted,
                            _ => AgentTaskStatus.Completed
                        };
                        run.Phase = "final";
                        run.Response = recoveredAgentMessage.Content;
                        run.ScriptsExecuted = recoveredAgentMessage.ScriptResults
                            ?? new List<AgentScriptResult>();
                        run.CompletedAt = recoveredAgentMessage.Timestamp;
                        run.UpdatedAt = DateTime.UtcNow;
                        run.Sequence++;
                        run.FinalResponse = new AgentChatResponse
                        {
                            Success = run.Status == AgentTaskStatus.Completed,
                            ConversationId = run.ConversationId,
                            PendingRequestId = run.RequestId,
                            Response = recoveredAgentMessage.Content,
                            ScriptsExecuted = new List<AgentScriptResult>(run.ScriptsExecuted),
                            ErrorMessage = run.Status == AgentTaskStatus.Completed ? null : run.ErrorMessage
                        };
                        await PersistRunAsync(run);
                        wasRunning = false;
                    }
                    if (wasRunning)
                    {
                        run.Status = AgentTaskStatus.Interrupted;
                        run.Phase = "final";
                        run.StatusNote = "Interrupted by an Omnipotent restart.";
                        run.ErrorMessage = "The process restarted before this run completed; it was not replayed because prior side effects may already have happened.";
                        run.CompletedAt = DateTime.UtcNow;
                        run.UpdatedAt = DateTime.UtcNow;
                        run.Sequence++;
                        foreach (var steering in run.SteeringMessages.Where(x => x.Status == "queued"))
                            steering.Status = "rejected";
                        run.FinalResponse = new AgentChatResponse
                        {
                            Success = false,
                            ConversationId = run.ConversationId,
                            PendingRequestId = run.RequestId,
                            Response = string.IsNullOrWhiteSpace(run.Response)
                                ? "_(This run was interrupted by an Omnipotent restart.)_"
                                : run.Response + "\n\n_(Interrupted by an Omnipotent restart.)_",
                            ErrorMessage = run.ErrorMessage
                        };
                        // As decided when the run was accepted: Alpha Lab and the scheduler retry their own
                        // work, so continuing it too would do it twice. A run saved before that decision was
                        // kept follows whether anyone was waiting on it.
                        run.AutoResumePending = run.AutoResumeAllowed ?? !run.Background;
                        await PersistRunAsync(run);
                        await AddNotificationAsync(new AgentNotification
                        {
                            NotificationId = "run" + run.RequestId,
                            Kind = "chat-interrupted",
                            Title = "KliveAgent run was interrupted by a restart",
                            Body = run.FinalResponse.Response,
                            ConversationId = run.ConversationId,
                            RequestId = run.RequestId
                        });
                        interrupted++;
                    }

                    // Mid-flight at the crash above, or cut off by a service shutdown and persisted as
                    // Interrupted: either way, continuation is considered once, after the load.
                    if (run.Status == AgentTaskStatus.Interrupted && run.AutoResumePending)
                        lock (interruptedAtBoot) interruptedAtBoot.Add(run);

                    run.FinalResponse ??= new AgentChatResponse
                    {
                        Success = run.Status == AgentTaskStatus.Completed,
                        ConversationId = run.ConversationId,
                        PendingRequestId = run.RequestId,
                        Response = string.IsNullOrWhiteSpace(run.Response)
                            ? run.ErrorMessage ?? "KliveAgent ended without a response."
                            : run.Response,
                        ErrorMessage = run.ErrorMessage
                    };
                    if (await ReconcileConversationFromRunAsync(run, lastActivity) is { } changedConversation)
                        changedConversations[changedConversation.ConversationId] = changedConversation;

                    pendingApiResponses[run.RequestId] = run;
                    string originalKey = ClientMessageKey(run.ConversationId, run.ClientMessageId);
                    if (originalKey != null) runByClientMessage[originalKey] = run.RequestId;
                    foreach (var steering in run.SteeringMessages)
                    {
                        string steeringKey = ClientMessageKey(run.ConversationId, steering.ClientMessageId);
                        if (steeringKey != null) runByClientMessage[steeringKey] = run.RequestId;
                    }
                    loaded++;
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex,
                        $"[KliveAgent] Skipped unreadable chat run {Path.GetFileName(file)}.", false);
                }
            }

            // Each conversation a run changed is saved once, however many of its runs changed it.
            foreach (var conversation in changedConversations.Values)
                await PersistConversationAsync(conversation);

            if (loaded > 0)
                await ServiceLog($"[KliveAgent] Loaded {loaded} durable chat run(s); {interrupted} interrupted by the previous shutdown"
                    + (changedConversations.Count > 0 ? $"; {changedConversations.Count} conversation(s) brought up to date." : "."));
        }

        /// <summary>
        /// Brings a conversation in line with a run loaded at start-up: the run's turn, its steering and its
        /// end are written into the conversation where they are missing or out of date. Returns the
        /// conversation when it changed (the caller saves each changed one once), else null. Every run of
        /// the last 7 days used to rewrite its conversation at every start, stamped with the boot time.
        /// <paramref name="lastActivity"/> is when the run last did anything, which dates what is added.
        /// </summary>
        private async Task<AgentConversation?> ReconcileConversationFromRunAsync(AgentPendingChatResponse run, DateTime lastActivity)
        {
            string deliveryStatus = run.Status switch
            {
                AgentTaskStatus.Completed => "completed",
                AgentTaskStatus.Cancelled => "cancelled",
                AgentTaskStatus.Interrupted => "interrupted",
                AgentTaskStatus.Failed => "failed",
                _ => "running"
            };
            // A run whose conversation is on disk but unreadable right now must not replace it.
            try { await EnsureConversationLoadedAsync(run.ConversationId); }
            catch (IOException) { return null; }
            var conversation = conversations.GetOrAdd(run.ConversationId, _ => new AgentConversation
            {
                ConversationId = run.ConversationId,
                SourceChannel = AgentSourceChannel.API,
                LastUpdated = run.CreatedAt
            });
            lock (ConversationSync(run.ConversationId))
            {
                conversation.Messages ??= new List<AgentMessage>();
                var steeringIds = run.SteeringMessages
                    .Select(x => x.MessageId)
                    .ToHashSet(StringComparer.Ordinal);
                bool changed = false;
                if (!conversation.Messages.Any(x =>
                    x.Role == AgentMessageRole.User && x.RequestId == run.RequestId
                    && !steeringIds.Contains(x.MessageId)))
                {
                    conversation.Messages.Add(new AgentMessage
                    {
                        MessageId = IsSafeIdentifier(run.ClientMessageId)
                            ? run.ClientMessageId
                            : Guid.NewGuid().ToString("N"),
                        RequestId = run.RequestId,
                        Role = AgentMessageRole.User,
                        Content = run.UserMessage ?? string.Empty,
                        Attachments = run.Attachments?.ToList() ?? new(),
                        SenderName = run.SenderName ?? "API",
                        Timestamp = run.CreatedAt,
                        DeliveryStatus = deliveryStatus
                    });
                    changed = true;
                }
                foreach (var steering in run.SteeringMessages.OrderBy(x => x.CreatedAt))
                {
                    if (conversation.Messages.Any(x => x.MessageId == steering.MessageId)) continue;
                    conversation.Messages.Add(new AgentMessage
                    {
                        MessageId = steering.MessageId,
                        RequestId = run.RequestId,
                        Role = AgentMessageRole.User,
                        Content = steering.Message,
                        SenderName = steering.SenderName,
                        Timestamp = steering.CreatedAt,
                        DeliveryStatus = steering.Status == "rejected"
                            ? "rejected"
                            : deliveryStatus
                    });
                    changed = true;
                }

                // The conversation already says how the turn ended when its reply and every one of its
                // messages carry the run's status.
                var agentMessage = conversation.Messages.FirstOrDefault(x =>
                    x.Role == AgentMessageRole.Agent && x.RequestId == run.RequestId);
                bool turnRecorded = agentMessage != null
                    && string.Equals(agentMessage.DeliveryStatus, deliveryStatus, StringComparison.OrdinalIgnoreCase)
                    && conversation.Messages.All(x => x.Role != AgentMessageRole.User || x.RequestId != run.RequestId
                        || string.Equals(x.DeliveryStatus, "rejected", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(x.DeliveryStatus, deliveryStatus, StringComparison.OrdinalIgnoreCase));
                if (!changed && turnRecorded) return null;

                ApplyTurnCompletionLocked(conversation, run.RequestId, run.FinalResponse, deliveryStatus, lastActivity);
                conversation.Messages = conversation.Messages
                    .OrderBy(x => x.Timestamp)
                    .ToList();
            }
            return conversation;
        }

        private Omnipotent.Services.Demiurge.Demiurge GetDemiurgeService() =>
            GetActiveServices()
                .OfType<Omnipotent.Services.Demiurge.Demiurge>()
                .FirstOrDefault(x => x.IsServiceActive() && x.Store != null);

        public async Task<AgentLongTermJobView> CreateLongTermJobAsync(
            AgentLongTermJobRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Goal))
                throw new ArgumentException("A long-term job requires a goal.");
            if (request.Goal.Length > 200_000)
                throw new ArgumentException("Goal is too large.");
            if (!string.IsNullOrWhiteSpace(request.ConversationId)
                && !IsSafeIdentifier(request.ConversationId))
                throw new ArgumentException("Invalid conversationId.");
            if (!string.IsNullOrWhiteSpace(request.ClientJobId)
                && !IsSafeIdentifier(request.ClientJobId))
                throw new ArgumentException("Invalid clientJobId.");
            if (!double.IsFinite(request.TokenBudgetUsd) || request.TokenBudgetUsd <= 0
                || !double.IsFinite(request.MoneyBudgetUsd) || request.MoneyBudgetUsd < 0
                || !double.IsFinite(request.MoneyAutonomousThresholdUsd)
                || request.MoneyAutonomousThresholdUsd < 0)
                throw new ArgumentException("Budgets must be finite; token budget must be positive and money budgets non-negative.");

            string cleanGoal = request.Goal.Trim();
            string name = string.IsNullOrWhiteSpace(request.Name)
                ? (cleanGoal.Length <= 72 ? cleanGoal : cleanGoal.Substring(0, 72)).Trim()
                : request.Name.Trim();
            int agentCap = Math.Clamp(request.SubAgentCap, 1, 32);

            await longTermJobCreationGate.WaitAsync();
            try
            {
                if (!string.IsNullOrWhiteSpace(request.ClientJobId)
                    && jobByClientId.TryGetValue(request.ClientJobId, out var existingJobId)
                    && longTermJobs.TryGetValue(existingJobId, out var existingLink))
                {
                    var existing = BuildLongTermJobView(existingLink);
                    var existingSteward = GetDemiurgeService()?.Store.GetSteward(existingLink.StewardId);
                    if (!string.Equals(existing.Goal, cleanGoal, StringComparison.Ordinal)
                        || !string.Equals(existing.Name, name, StringComparison.Ordinal)
                        || existingSteward == null
                        || existingSteward.TokenBudgetUsd != request.TokenBudgetUsd
                        || existingSteward.MoneyBudgetUsd != request.MoneyBudgetUsd
                        || existingSteward.MoneyAutonomousThresholdUsd
                            != request.MoneyAutonomousThresholdUsd
                        || existingSteward.SubAgentCap != agentCap)
                        throw new ArgumentException(
                            "clientJobId is already associated with different job parameters.");
                    return existing;
                }

                var demiurge = GetDemiurgeService()
                    ?? throw new InvalidOperationException("The Demiurge service is not ready.");
                Omnipotent.Services.Demiurge.Steward steward = null;
                try
                {
                    steward = await demiurge.CreateStewardAsync(
                        name,
                        cleanGoal,
                        request.TokenBudgetUsd,
                        request.MoneyBudgetUsd,
                        request.MoneyAutonomousThresholdUsd,
                        agentCap);
                    var receipt = demiurge.MessageStewardWithReceipt(
                        steward.StewardID,
                        cleanGoal,
                        Omnipotent.Services.Demiurge.StewardDirectiveKind.Task,
                        expectedArtifactPaths: request.ExpectedArtifactPaths ?? new List<string>());
                    if (!receipt.Accepted)
                        throw new InvalidOperationException(
                            receipt.Reason ?? "The Steward rejected its root job directive.");

                    var link = new AgentLongTermJobLink
                    {
                        ClientJobId = request.ClientJobId,
                        StewardId = steward.StewardID,
                        DirectiveId = receipt.DirectiveID,
                        ConversationId = request.ConversationId,
                        OriginatingMessageId = request.OriginatingMessageId,
                        LastObservedStatus = steward.Status.ToString()
                    };
                    // Persist before publishing the link or returning. A lost HTTP response can be
                    // retried with clientJobId and resolves to this same funded Steward.
                    await PersistLongTermJobAsync(link);
                    longTermJobs[link.JobId] = link;
                    if (!string.IsNullOrWhiteSpace(link.ClientJobId))
                        jobByClientId[link.ClientJobId] = link.JobId;
                    return BuildLongTermJobView(link);
                }
                catch
                {
                    // Steward creation wakes a Commander immediately. If linking fails, halt it so
                    // an invisible orphan cannot continue spending in the background.
                    if (steward != null)
                    {
                        try { demiurge.HaltSteward(steward.StewardID); } catch { }
                    }
                    throw;
                }
            }
            finally
            {
                longTermJobCreationGate.Release();
            }
        }

        public List<AgentLongTermJobView> GetLongTermJobs(bool activeOnly = false, int? limit = null) =>
            ApplyLongTermJobQuery(
                longTermJobs.Values.Select(BuildLongTermJobView),
                activeOnly,
                limit);

        internal static List<AgentLongTermJobView> ApplyLongTermJobQuery(
            IEnumerable<AgentLongTermJobView> jobs,
            bool activeOnly,
            int? limit)
        {
            var query = jobs.Where(job => !activeOnly
                || (!string.Equals(job.Status, "Completed", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(job.Status, "Archived", StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(job => job.CreatedAt);

            return limit.HasValue
                ? query.Take(Math.Clamp(limit.Value, 1, 50)).ToList()
                : query.ToList();
        }

        public AgentLongTermJobView GetLongTermJob(string jobId) =>
            !string.IsNullOrWhiteSpace(jobId) && longTermJobs.TryGetValue(jobId, out var link)
                ? BuildLongTermJobView(link)
                : null;

        public Omnipotent.Services.Demiurge.StewardCommandReceipt SteerLongTermJob(
            string jobId, string message)
        {
            if (!longTermJobs.TryGetValue(jobId ?? string.Empty, out var link))
                return new Omnipotent.Services.Demiurge.StewardCommandReceipt
                    { Status = "rejected", Reason = "Unknown jobId." };
            var demiurge = GetDemiurgeService();
            if (demiurge == null)
                return new Omnipotent.Services.Demiurge.StewardCommandReceipt
                    { Status = "rejected", Reason = "The Demiurge service is unavailable." };
            return demiurge.MessageStewardWithReceipt(
                link.StewardId,
                message,
                Omnipotent.Services.Demiurge.StewardDirectiveKind.Steering);
        }

        public bool StopLongTermJob(string jobId)
        {
            if (!longTermJobs.TryGetValue(jobId ?? string.Empty, out var link)) return false;
            var demiurge = GetDemiurgeService();
            var steward = demiurge?.Store.GetSteward(link.StewardId);
            if (steward == null
                || steward.Status is Omnipotent.Services.Demiurge.StewardStatus.Completed
                    or Omnipotent.Services.Demiurge.StewardStatus.Archived)
                return false;
            if (steward.HaltedFromStatus.HasValue) return true;
            return demiurge.HaltSteward(link.StewardId);
        }

        public async Task<bool> ResumeLongTermJobAsync(string jobId)
        {
            if (!longTermJobs.TryGetValue(jobId ?? string.Empty, out var link)) return false;
            var demiurge = GetDemiurgeService();
            var steward = demiurge?.Store.GetSteward(link.StewardId);
            if (steward == null
                || steward.Status is Omnipotent.Services.Demiurge.StewardStatus.Completed
                    or Omnipotent.Services.Demiurge.StewardStatus.Archived)
                return false;
            if (steward.HaltedFromStatus.HasValue)
                return demiurge.UnhaltSteward(link.StewardId);
            if (steward.Status is Omnipotent.Services.Demiurge.StewardStatus.Active
                or Omnipotent.Services.Demiurge.StewardStatus.Planning)
                return true;
            if (steward.Status == Omnipotent.Services.Demiurge.StewardStatus.BudgetPaused
                && !demiurge.Budget.IsWithinTokenBudget(steward.StewardID))
                return false;

            bool wasBlocked = steward.BlockedAt.HasValue
                || !string.IsNullOrWhiteSpace(steward.BlockedReason);
            var fromStatus = steward.Status;
            steward.Status = demiurge.RunningStatus(steward.StewardID);
            bool needsPlan = steward.Status == Omnipotent.Services.Demiurge.StewardStatus.Planning;
            steward.BlockedAt = null;
            steward.BlockedReason = null;
            steward.HaltedFromStatus = null;
            demiurge.Store.SaveSteward(steward);
            demiurge.RuntimeState.SetDisposition(
                steward.StewardID,
                Omnipotent.Services.Demiurge.StewardExecutionDisposition.Running);
            demiurge.RuntimeState.ClearBlocker(steward.StewardID);
            demiurge.RuntimeState.CloseCircuit(steward.StewardID);
            // Same three release steps /demiurge/resume performs — this dashboard path is a second
            // front door to the same state machine, and every one of them was missing here.
            // Closing the circuit alone still leaves the per-actor provider-admission deadline
            // standing, which refuses the wake below outright; a pause caught in a wake's startup
            // window leaves a cancel-on-birth flag that kills it; and the desktop reconcile is an
            // unbounded Docker round trip that has no business delaying the wake.
            demiurge.RuntimeState.ClearProviderAdmission(steward.StewardID);
            demiurge.CommanderRunner.ClearPendingCancellation(steward.StewardID);
            _ = demiurge.RefreshDesktopRegistryAsync();
            demiurge.EventLog.Append(new Omnipotent.Services.Demiurge.StewardEvent
            {
                StewardID = steward.StewardID,
                Type = wasBlocked
                    ? Omnipotent.Services.Demiurge.StewardEventTypes.StewardUnblocked
                    : Omnipotent.Services.Demiurge.StewardEventTypes.Status,
                Author = "klives",
                Text = "Steward resumed from the KliveAgent job dashboard.",
                PayloadJson = Omnipotent.Services.Demiurge.StewardLifecycleEvents.Payload(
                    fromStatus, steward.Status, wasBlocked ? "job-dashboard-unblock" : "job-dashboard-resume"),
            });
            demiurge.CommanderRunner.Wake(
                steward,
                needsPlan
                    ? "Steward resumed by Klives — continue planning and submit the Grand Plan for approval."
                    : "Steward resumed by Klives. Rehydrate current state and continue with the next concrete step.");
            // Pausing cancelled every worker mid-flight; without this the roster stays asleep until
            // each agent's quiet period elapses (20 min, doubling toward 4 h) and only the Commander
            // comes back — which reads as a resumed Steward doing nothing.
            demiurge.ResumeWorkers(steward);
            demiurge.DeliverPendingDirectives(steward.StewardID);
            return true;
        }

        private AgentLongTermJobView BuildLongTermJobView(AgentLongTermJobLink link)
        {
            var demiurge = GetDemiurgeService();
            var steward = demiurge?.Store.GetSteward(link.StewardId);
            var directive = demiurge?.Directives.Get(link.StewardId, link.DirectiveId);
            var lastEvent = demiurge?.EventLog.ReadTail(link.StewardId, 1).LastOrDefault();
            var pendingPlan = demiurge?.GrandPlans.Get(link.StewardId).Versions
                .Where(x => x.Status
                    == Omnipotent.Services.Demiurge.GrandPlanVersionStatus.PendingApproval)
                .OrderByDescending(x => x.Version)
                .FirstOrDefault();
            var blocker = demiurge?.RuntimeState.Get(link.StewardId).Blocker;
            string status = directive?.Status is Omnipotent.Services.Demiurge.StewardDirectiveStatus.Completed
                    or Omnipotent.Services.Demiurge.StewardDirectiveStatus.Failed
                    or Omnipotent.Services.Demiurge.StewardDirectiveStatus.Revoked
                ? directive.Status.ToString()
                : steward?.Status.ToString() ?? "Unavailable";
            string attentionKey = null;
            string attentionMessage = null;
            if (pendingPlan != null)
            {
                attentionKey = $"plan-{pendingPlan.Version}";
                attentionMessage = string.IsNullOrWhiteSpace(pendingPlan.Summary)
                    ? $"Grand Plan v{pendingPlan.Version} is ready for approval."
                    : $"Grand Plan v{pendingPlan.Version} is ready for approval: {pendingPlan.Summary}";
            }
            else if (steward?.Status is Omnipotent.Services.Demiurge.StewardStatus.Blocked
                or Omnipotent.Services.Demiurge.StewardStatus.BudgetPaused)
            {
                attentionKey = $"{steward.Status}-{blocker?.BlockerID ?? "steward"}";
                attentionMessage = blocker?.Summary
                    ?? steward.BlockedReason
                    ?? $"The job needs attention because it is {steward.Status}.";
            }
            DateTime lastUpdated = new[]
            {
                directive?.UpdatedAt ?? DateTime.MinValue,
                lastEvent?.Timestamp ?? DateTime.MinValue,
                blocker?.UpdatedAt ?? DateTime.MinValue,
                link.CreatedAt
            }.Max();
            return new AgentLongTermJobView
            {
                JobId = link.JobId,
                ClientJobId = link.ClientJobId,
                StewardId = link.StewardId,
                DirectiveId = link.DirectiveId,
                ConversationId = link.ConversationId,
                Name = steward?.Name ?? "Unavailable job",
                Goal = steward?.Goal ?? string.Empty,
                Status = status,
                RequiresPlanApproval = pendingPlan != null,
                AttentionRequired = attentionMessage != null,
                AttentionMessage = attentionMessage,
                AttentionKey = attentionKey,
                Result = directive?.CompletionSummary
                    ?? directive?.Acknowledgement
                    ?? lastEvent?.Text,
                ArtifactPaths = directive?.CompletionArtifactPaths == null
                    ? new List<string>()
                    : new List<string>(directive.CompletionArtifactPaths),
                CreatedAt = link.CreatedAt,
                CompletedAt = directive?.CompletedAt ?? steward?.CompletedAt,
                LastUpdated = lastUpdated
            };
        }

        private async Task MonitorLongTermJobsAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    foreach (var link in longTermJobs.Values)
                    {
                        try
                        {
                            if (link.CompletionNotifiedAt != null)
                            {
                                var demiurge = GetDemiurgeService();
                                if (!ReportedJobNeedsWatching(
                                        demiurge != null, demiurge?.Store.GetSteward(link.StewardId)?.Status))
                                    continue;
                            }
                            var view = BuildLongTermJobView(link);
                            bool linkChanged = false;
                            if (!string.Equals(link.LastObservedStatus, view.Status, StringComparison.Ordinal))
                            {
                                link.LastObservedStatus = view.Status;
                                linkChanged = true;
                            }

                            if (view.AttentionRequired
                                && !string.Equals(link.LastAttentionKey, view.AttentionKey, StringComparison.Ordinal))
                            {
                                string suffix = Regex.Replace(
                                    view.AttentionKey ?? "attention", @"[^A-Za-z0-9_-]", "");
                                if (suffix.Length > 48) suffix = suffix.Substring(0, 48);
                                await AddNotificationAsync(new AgentNotification
                                {
                                    NotificationId = "jobattention" + link.JobId + suffix,
                                    Kind = "job-attention",
                                    Title = $"Long-term job needs attention: {view.Name}",
                                    Body = view.AttentionMessage ?? "This job needs your attention.",
                                    ConversationId = link.ConversationId,
                                    JobId = link.JobId,
                                    StewardId = link.StewardId
                                });
                                link.LastAttentionKey = view.AttentionKey;
                                linkChanged = true;
                            }

                            bool terminal = IsTerminalJobStatus(view.Status);
                            if (terminal && link.CompletionNotifiedAt == null)
                            {
                                await AddNotificationAsync(new AgentNotification
                                {
                                    NotificationId = "job" + link.JobId,
                                    Kind = "job-completed",
                                    Title = view.Status == "Completed"
                                        ? $"Long-term job finished: {view.Name}"
                                        : $"Long-term job ended ({view.Status}): {view.Name}",
                                    Body = view.Result ?? $"Job ended with status {view.Status}.",
                                    ConversationId = link.ConversationId,
                                    JobId = link.JobId,
                                    StewardId = link.StewardId,
                                    ArtifactPaths = view.ArtifactPaths
                                });
                                link.CompletionNotifiedAt = DateTime.UtcNow;
                                linkChanged = true;
                            }
                            if (linkChanged) await PersistLongTermJobAsync(link);
                        }
                        catch (Exception ex)
                        {
                            try
                            {
                                await ServiceLogError(
                                    ex,
                                    $"[KliveAgent] Could not refresh long-term job {link.JobId}.",
                                    false);
                            }
                            catch { }
                        }
                    }
                    await Task.Delay(TimeSpan.FromSeconds(10), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    try { await ServiceLogError(ex, "[KliveAgent] Long-term job monitor failed (non-fatal).", false); } catch { }
                    try { await Task.Delay(TimeSpan.FromSeconds(10), token); } catch { break; }
                }
            }
        }

        /// <summary>Whether a job whose end was already reported still has something to watch for. Its Steward
        /// can outlive the job's directive by months and need Klives again, and an archived one can come back,
        /// so this goes by the Steward's status now. With Demiurge down there is nothing to read; the next
        /// pass looks again.</summary>
        internal static bool ReportedJobNeedsWatching(
            bool demiurgeUp, Omnipotent.Services.Demiurge.StewardStatus? stewardStatus) =>
            demiurgeUp && stewardStatus is not (null
                or Omnipotent.Services.Demiurge.StewardStatus.Completed
                or Omnipotent.Services.Demiurge.StewardStatus.Archived);

        private static bool IsTerminalJobStatus(string? status) =>
            status is "Completed" or "Failed" or "Revoked" or "Archived";

        private async Task PersistLongTermJobAsync(AgentLongTermJobLink link)
        {
            var path = Path.Combine(
                OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentJobsDirectory),
                link.JobId + ".json");
            await GetDataHandler().SerialiseObjectToFile(path, link);
        }

        private async Task LoadLongTermJobsAsync()
        {
            string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentJobsDirectory);
            if (!Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir, "*.json"))
            {
                try
                {
                    var link = await GetDataHandler()
                        .ReadAndDeserialiseDataFromFile<AgentLongTermJobLink>(file);
                    if (link != null && IsSafeIdentifier(link.JobId)
                        && IsSafeIdentifier(link.StewardId))
                    {
                        longTermJobs[link.JobId] = link;
                        if (IsSafeIdentifier(link.ClientJobId))
                            jobByClientId[link.ClientJobId] = link.JobId;
                    }
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex,
                        $"[KliveAgent] Skipped unreadable long-term job {Path.GetFileName(file)}.", false);
                }
            }
        }

        // ── Automatic continuation after a restart ──

        /// <summary>Runs found mid-flight at load (the process restarted under them).</summary>
        private readonly List<AgentPendingChatResponse> interruptedAtBoot = new();

        /// <summary>At most this many automatic continuations IN A ROW THAT GOT NOWHERE chain from one
        /// request, so a crash loop cannot keep restarting the same work. A continuation that made
        /// progress before the next restart does not count: on a day with twelve to fifteen deploys a
        /// flat limit of two ended a long task at its third restart however well it was going.</summary>
        internal const int MaxAutoResumes = 2;

        /// <summary>How much of the original request a continuation carries.</summary>
        internal const int ContinuationTaskChars = 60_000;

        /// <summary>Whether a run did anything before it was interrupted.</summary>
        internal static bool MadeProgress(AgentPendingChatResponse run) =>
            run != null && (run.Iteration >= 2 || (run.ScriptsExecuted?.Count ?? 0) > 0
                || (run.Activity?.Any(a => a.Kind is "tool" or "script" or "action") ?? false));

        /// <summary>The count a continuation of <paramref name="resumedFrom"/> starts with.</summary>
        internal static int NextResumeCount(AgentPendingChatResponse? resumedFrom) =>
            resumedFrom == null ? 0 : MadeProgress(resumedFrom) && resumedFrom.ResumeCount > 0 ? resumedFrom.ResumeCount : resumedFrom.ResumeCount + 1;

        /// <summary>Whether a continuation of <paramref name="run"/> starts as having read outside text: the run had, someone
        /// else asked for it, or its record is from before that was kept.</summary>
        private bool ContinuesOutsideText(AgentPendingChatResponse run) =>
            run.ReadOutside != false || run.ResumedFromRequestId == null && !V2Engine.IsKlives(run.SenderName);

        /// <summary>How long a continuation waits for the interrupted run to finish unwinding.</summary>
        private static readonly TimeSpan InterruptedRunUnwindWait = TimeSpan.FromMinutes(3);

        internal static bool ShouldAutoResume(AgentPendingChatResponse run, DateTime nowUtc, int maxAgeHours) =>
            run != null
            && run.Status == AgentTaskStatus.Interrupted
            && run.AutoResumeAllowed != false
            && run.ResumeCount < MaxAutoResumes
            && !string.IsNullOrWhiteSpace(run.UserMessage)
            && nowUtc - run.CreatedAt <= TimeSpan.FromHours(Math.Max(1, maxAgeHours));

        /// <summary>
        /// The turn that continues an interrupted run. The conversation history already carries the
        /// request and the interrupted reply; what it does NOT carry is the computer/mail/account work
        /// in between, which only exists in the run's activity timeline — so that is spelled out.
        /// </summary>
        internal static string BuildContinuationMessage(AgentPendingChatResponse run)
        {
            static string Clip(string? s, int max)
            {
                s = (s ?? "").Trim();
                return s.Length <= max ? s : s[..max] + "…";
            }
            static string OneLine(string? s) => (s ?? "").Replace("\r", "").Replace('\n', ' ');
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("[Automatic continuation after an Omnipotent restart]");
            sb.AppendLine($"Omnipotent restarted while you were working on this request from Klives (started {TemporalFormat.StampMinute(run.CreatedAt)}):");
            sb.AppendLine();
            // The request in full. It used to be cut at 4,000 characters, and a brief from another service
            // runs to 33 KB: the continuation was then working from the first eighth of its task.
            sb.AppendLine("“" + Clip(run.UserMessage, ContinuationTaskChars) + "”");
            var steering = run.SteeringMessages?.Where(s => s.Status == "applied").ToList() ?? new();
            if (steering.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Guidance added while you worked:");
                foreach (var s in steering) sb.AppendLine("- " + (string.IsNullOrWhiteSpace(s.SenderName) ? "" : OneLine(s.SenderName) + ": ") + Clip(s.Message, 600));
            }
            if (run.Ledger is { IsEmpty: false } ledger)
            {
                sb.AppendLine();
                sb.AppendLine("Your own ledger from that run (it is restored: keep using task_ledger):");
                sb.AppendLine(ledger.Render());
            }
            var activity = run.Activity ?? new();
            if (activity.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("What you had done before the restart (oldest first):");
                foreach (var a in activity.TakeLast(60))
                    sb.AppendLine($"- [{TemporalFormat.StampMinute(a.Timestamp)}] step {a.Iteration} {a.Kind}: {Clip(a.Text, 200)}");
            }
            var scripts = run.ScriptsExecuted ?? new();
            if (scripts.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Your last scripts (of {scripts.Count}; their variables are gone with the restart, so redo what you still need):");
                foreach (var script in scripts.TakeLast(6))
                {
                    sb.AppendLine($"- {(script.Success ? "OK" : "FAILED")}: {Clip(OneLine(script.Code), 300)}");
                    string outcome = script.Success ? script.Output : script.ErrorMessage;
                    if (!string.IsNullOrWhiteSpace(outcome)) sb.AppendLine("    → " + Clip(OneLine(outcome), 300));
                }
            }
            if (!string.IsNullOrWhiteSpace(run.Response))
            {
                sb.AppendLine();
                sb.AppendLine("What you had told him so far:");
                sb.AppendLine(Clip(run.Response, 1500));
            }
            sb.AppendLine();
            sb.Append("Your desktop, its browser sign-ins, KliveMail and the account registry kept their state. Re-check where things "
                + "actually stand (inspect the page, the mailbox, account_list) and CONTINUE from there. Do not redo steps that already "
                + "succeeded — never create a second account — and finish everything he asked for.");
            return sb.ToString();
        }

        private async Task ResumeInterruptedRunsAsync(CancellationToken serviceToken, long generation)
        {
            List<AgentPendingChatResponse> candidates;
            lock (interruptedAtBoot)
            {
                candidates = interruptedAtBoot.ToList();
                interruptedAtBoot.Clear();
            }
            if (candidates.Count == 0) return;
            try
            {
                bool enabled = await GetBoolOmniSetting("KliveAgent_AutoResumeInterruptedRuns", defaultValue: true);
                int maxAgeHours = await GetIntOmniSetting("KliveAgent_AutoResumeMaxAgeHours", 6);
                // One continuation per conversation: only its most recent interrupted run matters.
                var latestPerConversation = candidates.GroupBy(r => r.ConversationId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(r => r.CreatedAt).First())
                    .ToHashSet();
                foreach (var run in candidates.OrderBy(r => r.CreatedAt))
                {
                    if (serviceToken.IsCancellationRequested || generation != Volatile.Read(ref serviceGeneration)) return;
                    // After an in-process restart the interrupted run itself can still be unwinding (a
                    // tool running out its own deadline). A message sent now would become steering for
                    // that dead run, so wait for it, then drop its stale mapping.
                    var unwindDeadline = DateTime.UtcNow + InterruptedRunUnwindWait;
                    while (activeRunByConversation.TryGetValue(run.ConversationId, out var activeId)
                           && string.Equals(activeId, run.RequestId, StringComparison.Ordinal)
                           && DateTime.UtcNow < unwindDeadline)
                    {
                        try { await Task.Delay(1000, serviceToken); }
                        catch (OperationCanceledException) { return; }
                    }
                    ((ICollection<KeyValuePair<string, string>>)activeRunByConversation)
                        .Remove(new KeyValuePair<string, string>(run.ConversationId, run.RequestId));

                    bool resume = enabled
                        && latestPerConversation.Contains(run)
                        && ShouldAutoResume(run, DateTime.UtcNow, maxAgeHours)
                        && !activeRunByConversation.ContainsKey(run.ConversationId)
                        && !pendingApiResponses.Values.Any(r => r.ResumedFromRequestId == run.RequestId);
                    if (resume)
                    {
                        var receipt = await QueueIncomingApiMessageAsync(BuildContinuationMessage(run), run.ConversationId,
                            "System", "resume_" + run.RequestId, null, resumedFrom: run, background: run.Background);
                        if (receipt.IsPending)
                        {
                            // The interruption is being handled; it no longer needs Klives' attention.
                            try { await MarkNotificationReadAsync("run" + run.RequestId); } catch { }
                            await ServiceLog($"[KliveAgent] Automatically continuing run {run.RequestId} (interrupted by a restart) as {receipt.PendingRequestId}.");
                        }
                        else
                        {
                            await ServiceLog($"[KliveAgent] Could not continue interrupted run {run.RequestId}: {receipt.ErrorMessage ?? receipt.Response}");
                        }
                    }

                    // Considered exactly once: a later restart must not continue the same work again.
                    lock (run)
                    {
                        run.AutoResumePending = false;
                        TouchRunLocked(run);
                    }
                    try { await PersistRunAsync(run); }
                    catch (Exception ex)
                    {
                        try { await ServiceLogError(ex, $"[KliveAgent] Could not persist the resume decision for run {run.RequestId}.", false); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                try { await ServiceLogError(ex, "[KliveAgent] Automatic continuation of interrupted runs failed.", false); } catch { }
            }
        }

        // ── Display-time secret reveal (Klives' authenticated views only) ──

        /// <summary>Resolves {account:service/field} references for Klives' own dashboard. The stored
        /// conversation, the model's history and every notification keep the reference; only the
        /// response rendered to Klives carries the value. Fail-soft: unresolvable text is unchanged.</summary>
        public string RevealForKlives(string? text)
        {
            if (string.IsNullOrEmpty(text) || !text.Contains("{account:", StringComparison.OrdinalIgnoreCase)) return text ?? "";
            try
            {
                var registry = GetActiveServices().OfType<Omnipotent.Services.AccountRegistry.AccountRegistry>()
                    .FirstOrDefault(s => s.IsServiceActive());
                return registry?.Store?.RevealPlaceholders(text) ?? text;
            }
            catch { return text; }
        }

        /// <summary>A reveal-applied copy of a run snapshot. FinalResponse is cloned first: snapshots
        /// share it with the live run, and the live run must keep the reference.
        /// <paramref name="reveal"/> is the caller's accounts.secrets.reveal grant: the chat routes only
        /// need kliveagent.history.read, so without it the references are returned exactly as stored.</summary>
        public AgentPendingChatResponse? RevealRunForKlives(AgentPendingChatResponse? run, bool reveal)
        {
            // Whoever is asking: scripts, their output and activity lines never leave with a literal secret.
            // A run recorded before the guard existed is masked here; its file is left as it is.
            SecretGuard.MaskRunView(run);
            if (run == null || !reveal) return run;
            run.Response = RevealForKlives(run.Response);
            if (run.FinalResponse != null)
            {
                var copy = run.FinalResponse.ShallowCopy();
                copy.Response = RevealForKlives(copy.Response);
                run.FinalResponse = copy;
            }
            return run;
        }

        /// <summary>A reveal-applied conversation view (its messages are already clones). Without the
        /// caller's accounts.secrets.reveal grant (<paramref name="reveal"/>) it is returned unchanged.</summary>
        public AgentConversationView? RevealConversationForKlives(AgentConversationView? view, bool reveal)
        {
            SecretGuard.MaskConversationView(view);
            if (view == null || !reveal) return view;
            foreach (var message in view.Messages) message.Content = RevealForKlives(message.Content);
            for (int i = 0; i < view.RecentRuns.Count; i++) view.RecentRuns[i] = RevealRunForKlives(view.RecentRuns[i], reveal)!;
            return view;
        }

        // ── Reaching Klives off-site ──

        /// <summary>The dashboard origin used in links sent to Klives (Discord, notifications).</summary>
        internal const string WebsiteBaseUrl = "https://klive.uk";

        /// <summary>A run whose result someone was polling this recently was watched as it finished.</summary>
        internal static readonly TimeSpan WatchedRunWindow = TimeSpan.FromSeconds(45);

        /// <summary>conversationId → when the agent last messaged Klives itself (notify_klives), so the
        /// automatic "finished" DM never repeats a message the agent already chose to send.</summary>
        private readonly ConcurrentDictionary<string, DateTime> directMessagesToKlives = new(StringComparer.OrdinalIgnoreCase);

        internal static string ConversationLink(string conversationId) =>
            $"{WebsiteBaseUrl}/kliveagent?conversation={Uri.EscapeDataString(conversationId ?? "")}";

        internal static string BuildFinishedDm(AgentPendingChatResponse run, TimeSpan duration)
        {
            string prompt = (run.UserMessage ?? "").Trim().ReplaceLineEndings(" ");
            if (prompt.Length > 140) prompt = prompt[..140].TrimEnd() + "…";
            // A v2 run's outcome says how the goal went; its status only says the run itself ended.
            string head = (run.Status == AgentTaskStatus.Completed ? run.Outcome : null) switch
            {
                "needs_you" => "❓ **KliveAgent needs your OK** to go on with",
                "partial" => "⚠️ **KliveAgent got partway** through",
                "blocked" => "⛔ **KliveAgent is blocked** on",
                _ => run.Status switch
                {
                    AgentTaskStatus.Completed => "✅ **KliveAgent finished** your request",
                    AgentTaskStatus.Interrupted => "⚠️ **KliveAgent was interrupted** working on",
                    AgentTaskStatus.Cancelled => "⚠️ **KliveAgent stopped** working on",
                    _ => "⚠️ **KliveAgent couldn't finish**",
                },
            };
            // Deliberately never the reply itself: it may carry credentials Klives asked for, and
            // those belong on the authenticated dashboard, not in a Discord message.
            return $"{head}: “{prompt}” ({KliveAgentBrain.FormatElapsed(duration)}).\n"
                + $"The full reply is waiting here: {ConversationLink(run.ConversationId)}";
        }

        /// <summary>Discord DM for a long run that finished while nobody was watching, so "come back
        /// later" has something to come back to. Never fires for a run Klives stopped himself.</summary>
        private async Task NotifyRunFinishedOffSiteAsync(AgentPendingChatResponse run)
        {
            try
            {
                if (run.StopReason == AgentChatRunControl.StopReasonUser) return;
                if (!await GetBoolOmniSetting("KliveAgent_DiscordDmOnFinish", defaultValue: true)) return;
                int minMinutes = await GetIntOmniSetting("KliveAgent_FinishedDmMinMinutes", 3);
                var duration = (run.CompletedAt ?? DateTime.UtcNow) - run.CreatedAt;
                if (duration < TimeSpan.FromMinutes(Math.Max(0, minMinutes))) return;
                if (directMessagesToKlives.TryGetValue(run.ConversationId ?? "", out var messagedAt)
                    && messagedAt >= run.CreatedAt
                    && run.Status == AgentTaskStatus.Completed) return;
                await SendDiscordToKlivesAsync(BuildFinishedDm(run, duration));
            }
            catch (Exception ex)
            {
                try { await ServiceLogError(ex, "[KliveAgent] Could not send the run-finished Discord message.", false); } catch { }
            }
        }

        /// <summary>Tells Klives once, after the run, which actions it left out because its request had no permission for them.</summary>
        internal async Task ReportSkippedAsync(V2.V2RunAuthority? authority)
        {
            if (authority?.TakeSkippedNotice() is not { } notice) return;
            try
            {
                notice = SecretGuard.MaskText(notice) ?? notice;
                await ServiceLog("[KliveAgent] " + notice);
                await SendDiscordToKlivesAsync(notice);
            }
            catch (Exception ex)
            {
                try { await ServiceLogError(ex, "[KliveAgent] Could not tell Klives what a run skipped.", false); } catch { }
            }
        }

        private async Task SendDiscordToKlivesAsync(string text)
        {
            await ExecuteServiceMethod<Omnipotent.Services.KliveBot_Discord.KliveBotDiscord>("SendMessageToKlives", text);
        }

        /// <summary>The notify_klives tool: a Discord DM plus a website result entry. Used when Klives
        /// asked to be messaged, or for something he must know before the run ends.</summary>
        public async Task<string> NotifyKlivesAsync(string message, string? conversationId)
        {
            if (string.IsNullOrWhiteSpace(message)) return "Error: 'message' is required.";
            string text = message.Trim();
            if (text.Length > 1800) text = text[..1800] + "…";
            string? link = !string.IsNullOrWhiteSpace(conversationId) && IsSafeIdentifier(conversationId)
                ? ConversationLink(conversationId) : null;
            bool discordOk = false;
            string? discordError = null;
            try
            {
                await SendDiscordToKlivesAsync(link == null ? text : $"{text}\n{link}");
                discordOk = true;
            }
            catch (Exception ex) { discordError = ex.Message; }

            try
            {
                await AddNotificationAsync(new AgentNotification
                {
                    NotificationId = "msg" + Guid.NewGuid().ToString("N"),
                    Kind = "agent-message",
                    Title = "KliveAgent messaged you",
                    Body = text,
                    ConversationId = IsSafeIdentifier(conversationId) ? conversationId : null,
                });
            }
            catch { /* the Discord message is the primary channel */ }

            if (!string.IsNullOrWhiteSpace(conversationId))
                directMessagesToKlives[conversationId] = DateTime.UtcNow;
            return discordOk
                ? $"Sent to Klives on Discord at {Data_Handling.TemporalFormat.NowStamp()} (also listed in the website's Results panel)."
                : $"Discord delivery failed ({discordError}); the message is listed in the website's Results panel only.";
        }

        /// <summary>
        /// A message from the stats watch (script failures up, provider slow): one Discord message and a
        /// Results entry. KliveAgent_HealthAlerts switches the messages off; the watch keeps counting, and
        /// its state stays on the script-health route either way.
        /// </summary>
        private async Task RaiseHealthAlertAsync(KliveAgentHealthAlert alert)
        {
            try
            {
                if (!await GetBoolOmniSetting("KliveAgent_HealthAlerts", true)) return;
                await ServiceLog($"[KliveAgent] Health alert ({alert.Kind}): {alert.Message}");
                try { await SendDiscordToKlivesAsync(alert.Message); }
                catch (Exception ex) { _ = ServiceLogError(ex, "[KliveAgent] A health alert did not reach Discord.", false); }
                await AddNotificationAsync(new AgentNotification
                {
                    NotificationId = "hlt" + Guid.NewGuid().ToString("N"),
                    Kind = "health-" + alert.Kind,
                    Title = alert.Title,
                    Body = alert.Message,
                });
            }
            catch (Exception ex) { _ = ServiceLogError(ex, "[KliveAgent] A health alert could not be recorded.", false); }
        }

        public List<AgentNotification> GetNotifications(bool unreadOnly = false, int? limit = null) =>
            ApplyNotificationQuery(notifications.Values, unreadOnly, limit);

        internal static List<AgentNotification> ApplyNotificationQuery(
            IEnumerable<AgentNotification> source,
            bool unreadOnly,
            int? limit)
        {
            var query = source
                .Where(x => !unreadOnly || x.ReadAt == null)
                .OrderByDescending(x => x.CreatedAt);

            return limit.HasValue
                ? query.Take(Math.Clamp(limit.Value, 1, 50)).ToList()
                : query.ToList();
        }

        public async Task<bool> MarkNotificationReadAsync(string notificationId)
        {
            if (!notifications.TryGetValue(notificationId ?? string.Empty, out var notification))
                return false;
            notification.ReadAt ??= DateTime.UtcNow;
            await PersistNotificationAsync(notification);
            return true;
        }

        /// <summary>How long "mark all read" holds its request while the read-marks are written.</summary>
        internal static readonly TimeSpan MarkAllReadWait = TimeSpan.FromSeconds(2);

        public Task<int> MarkAllNotificationsReadAsync() =>
            MarkAllReadAsync(notifications.Values, PersistNotificationAsync, MarkAllReadWait,
                ex => _ = ServiceLogError(ex, "[KliveAgent] Could not persist a notification read-mark.", false));

        /// <summary>
        /// Marks every unread notification read in memory at once, then writes the marks a few at a time.
        /// The request waits at most <paramref name="wait"/>; any writes still going finish in the background.
        /// Until 2026-11-11 the marks were written one after another, each an atomic write through the
        /// shared file queue, and "mark all read" held its request for 217–220 s (three calls, 14 Oct).
        /// </summary>
        internal static async Task<int> MarkAllReadAsync(
            IEnumerable<AgentNotification> source,
            Func<AgentNotification, Task> persist,
            TimeSpan wait,
            Action<Exception> onError,
            int concurrency = 6)
        {
            var unread = source.Where(n => n.ReadAt == null).ToList();
            if (unread.Count == 0) return 0;
            var now = DateTime.UtcNow;
            foreach (var notification in unread) notification.ReadAt = now;

            // Not disposed here: writes still running after the wait keep using it, and it is released
            // with the last of them.
            var slots = new SemaphoreSlim(Math.Max(1, concurrency));
            var writes = unread.Select(async notification =>
            {
                await slots.WaitAsync().ConfigureAwait(false);
                try { await persist(notification).ConfigureAwait(false); }
                catch (Exception ex) { try { onError(ex); } catch { } }
                finally { slots.Release(); }
            }).ToList();
            var all = Task.WhenAll(writes);
            _ = all.ContinueWith(_ => slots.Dispose(), TaskScheduler.Default);
            await Task.WhenAny(all, Task.Delay(wait)).ConfigureAwait(false);
            return unread.Count;
        }

        private async Task AddNotificationAsync(AgentNotification notification)
        {
            if (notifications.ContainsKey(notification.NotificationId)) return;
            // Persist first: a process exit can delay in-memory visibility, but can never leave a
            // notification that looked accepted and then vanished after restart.
            Exception lastError = null;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    await PersistNotificationAsync(notification);
                    lastError = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < 2) await Task.Delay(250 * (attempt + 1));
                }
            }
            if (lastError != null) throw lastError;
            notifications.TryAdd(notification.NotificationId, notification);
        }

        private async Task PersistNotificationAsync(AgentNotification notification)
        {
            var path = Path.Combine(
                OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentNotificationsDirectory),
                notification.NotificationId + ".json");
            await GetDataHandler().SerialiseObjectToFile(path, notification);
        }

        private async Task LoadNotificationsAsync()
        {
            string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentNotificationsDirectory);
            if (!Directory.Exists(dir)) return;
            // Straight from disk, a few at a time, as conversations are: one by one through the shared file
            // queue, which is busiest at start-up, the load grew with every notification ever made.
            await Parallel.ForEachAsync(Directory.GetFiles(dir, "*.json"),
                new ParallelOptions { MaxDegreeOfParallelism = ConversationLoadParallelism },
                async (file, _) =>
                {
                    try
                    {
                        string json = await File.ReadAllTextAsync(file).ConfigureAwait(false);
                        var notification = JsonConvert.DeserializeObject<AgentNotification>(json);
                        if (notification != null && IsSafeIdentifier(notification.NotificationId))
                            notifications[notification.NotificationId] = notification;
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            await ServiceLogError(ex,
                                $"[KliveAgent] Skipped unreadable notification {Path.GetFileName(file)}.", false);
                        }
                        catch { }
                    }
                });
            // Start-up does not wait for the expired files to go.
            var expired = TakeExpiredNotifications(DateTime.UtcNow);
            if (expired.Count > 0) _ = Task.Run(() => DeleteNotificationFilesAsync(expired));
        }

        /// <summary>A notification Klives has read is kept this long.</summary>
        internal static readonly TimeSpan ReadNotificationRetention = TimeSpan.FromDays(30);

        /// <summary>At most this many notifications are kept, newest first, read or not.</summary>
        internal const int NotificationCap = 1000;

        /// <summary>How often notifications past their retention are cleared while running.</summary>
        private static readonly TimeSpan NotificationPruneInterval = TimeSpan.FromHours(1);

        /// <summary>The notifications past their retention: read ones older than
        /// <see cref="ReadNotificationRetention"/>, and any beyond the newest <see cref="NotificationCap"/>.</summary>
        internal static List<AgentNotification> SelectExpiredNotifications(IEnumerable<AgentNotification> source, DateTime nowUtc)
        {
            var expired = new List<AgentNotification>();
            int kept = 0;
            foreach (var notification in source.OrderByDescending(x => x.CreatedAt))
            {
                bool readAndOld = notification.ReadAt != null && nowUtc - notification.CreatedAt > ReadNotificationRetention;
                if (readAndOld || kept >= NotificationCap) expired.Add(notification);
                else kept++;
            }
            return expired;
        }

        /// <summary>Removes the expired notifications from memory and returns them (their files are still there).</summary>
        private List<AgentNotification> TakeExpiredNotifications(DateTime nowUtc)
        {
            var taken = new List<AgentNotification>();
            foreach (var notification in SelectExpiredNotifications(notifications.Values, nowUtc))
                if (notifications.TryRemove(new KeyValuePair<string, AgentNotification>(notification.NotificationId, notification)))
                    taken.Add(notification);
            return taken;
        }

        private async Task DeleteNotificationFilesAsync(List<AgentNotification> expired)
        {
            string dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentNotificationsDirectory);
            int failed = 0;
            foreach (var notification in expired)
            {
                try { await GetDataHandler().DeleteFile(Path.Combine(dir, notification.NotificationId + ".json")); }
                catch { failed++; }
            }
            try
            {
                await ServiceLog($"[KliveAgent] Cleared {expired.Count - failed} expired notification(s)"
                    + (failed > 0 ? $"; {failed} file(s) could not be deleted and go at the next clear-out." : "."));
            }
            catch { }
        }

        /// <summary>The conversation list. Reads each conversation's count and last message in place and
        /// walks the runs once: it used to copy every conversation's messages and snapshot every run of
        /// each, screenshots included, on every load of the list.</summary>
        public List<object> GetConversationSummaries()
        {
            // conversationId → (latest run, latest run still working), from one pass over the runs.
            var runsByConversation = new Dictionary<string, (AgentPendingChatResponse Latest, AgentPendingChatResponse? Active)>(
                StringComparer.OrdinalIgnoreCase);
            foreach (var run in pendingApiResponses.Values)
            {
                if (string.IsNullOrEmpty(run.ConversationId)) continue;
                runsByConversation.TryGetValue(run.ConversationId, out var seen);
                var latest = seen.Latest == null || run.CreatedAt > seen.Latest.CreatedAt ? run : seen.Latest;
                var active = run.CompletedAt == null && (seen.Active == null || run.CreatedAt > seen.Active.CreatedAt)
                    ? run : seen.Active;
                runsByConversation[run.ConversationId] = (latest, active);
            }

            var rows = new List<(DateTime LastUpdated, object Row)>();
            foreach (var conversation in conversations.Values)
            {
                DateTime lastUpdated;
                int messageCount;
                string? lastMessage;
                lock (ConversationSync(conversation.ConversationId))
                {
                    lastUpdated = conversation.LastUpdated;
                    messageCount = conversation.Messages?.Count ?? 0;
                    lastMessage = messageCount > 0 ? conversation.Messages![messageCount - 1]?.Content : null;
                }
                runsByConversation.TryGetValue(conversation.ConversationId, out var runs);
                rows.Add((lastUpdated, new
                {
                    conversationId = conversation.ConversationId,
                    sourceChannel = conversation.SourceChannel.ToString(),
                    lastUpdated,
                    messageCount,
                    lastMessage = TruncateSummary(lastMessage),
                    activeRun = runs.Active == null ? null : SummarizeActiveRun(runs.Active),
                    latestRunStatus = runs.Latest?.Status.ToString()
                }));
            }
            return rows.OrderByDescending(r => r.LastUpdated).Select(r => r.Row).ToList();
        }

        /// <summary>What the list says about a run still working: enough to show it and find it, not its
        /// scripts, activity or screenshot (the conversation's own view carries those).</summary>
        private static object SummarizeActiveRun(AgentPendingChatResponse run)
        {
            lock (run)
            {
                return new
                {
                    requestId = run.RequestId,
                    conversationId = run.ConversationId,
                    status = run.Status,
                    phase = run.Phase,
                    statusNote = run.StatusNote,
                    iteration = run.Iteration,
                    sequence = run.Sequence,
                    createdAt = run.CreatedAt,
                    updatedAt = run.UpdatedAt,
                };
            }
        }

        public AgentConversationView GetConversation(string conversationId)
        {
            if (!conversations.TryGetValue(conversationId, out var conversation)) return null;
            // Outside the conversation's lock: a live run appending to it does not wait on this scan.
            var recentRuns = GetPendingApiResponses(conversationId)
                .Take(20)
                .ToList();
            lock (ConversationSync(conversationId))
            {
                return new AgentConversationView
                {
                    ConversationId = conversation.ConversationId,
                    SourceChannel = conversation.SourceChannel,
                    LastUpdated = conversation.LastUpdated,
                    Messages = (conversation.Messages ?? new List<AgentMessage>())
                        .Select(CloneMessage)
                        .ToList(),
                    RecentRuns = recentRuns,
                    Engine = conversation.Engine,
                };
            }
        }

        private static string TruncateSummary(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            return text.Length <= 100 ? text : text.Substring(0, 100);
        }

        private static AgentMessage CloneMessage(AgentMessage message) => new()
        {
            MessageId = message.MessageId,
            RequestId = message.RequestId,
            Role = message.Role,
            Content = message.Content,
            Attachments = message.Attachments?.ToList() ?? new(),
            Timestamp = message.Timestamp,
            ScriptResult = message.ScriptResult,
            ScriptResults = message.ScriptResults == null
                ? null
                : new List<AgentScriptResult>(message.ScriptResults),
            SenderName = message.SenderName,
            DeliveryStatus = message.DeliveryStatus,
            Outcome = message.Outcome,
        };

        public List<AgentCapabilityDefinition> GetCapabilities(string? category = null)
        {
            return Capabilities.GetCapabilities(category);
        }

        public async Task<AgentCapabilityInvocationResult> ExecuteCapabilityAsync(AgentCapabilityInvocationRequest request, AgentCapabilityInvocationContext context)
        {
            var result = await Capabilities.ExecuteAsync(request, context);
            Stats.RecordCapability(
                request.Capability,
                result.Success,
                result.RequiresConfirmation && !result.Success,
                result.DurationMs);
            return result;
        }

        // ── Persistence ──

        private async Task EnsureDirectories()
        {
            var dirs = new[]
            {
                OmniPaths.GlobalPaths.KliveAgentDirectory,
                OmniPaths.GlobalPaths.KliveAgentMemoriesDirectory,
                OmniPaths.GlobalPaths.KliveAgentConversationsDirectory,
                OmniPaths.GlobalPaths.KliveAgentChatRunsDirectory,
                OmniPaths.GlobalPaths.KliveAgentJobsDirectory,
                OmniPaths.GlobalPaths.KliveAgentNotificationsDirectory,
                OmniPaths.GlobalPaths.KliveAgentBackgroundTasksDirectory,
                OmniPaths.GlobalPaths.KliveAgentScheduledTasksDirectory,
                OmniPaths.GlobalPaths.KliveAgentScriptLogsDirectory,
            };

            foreach (var dir in dirs)
            {
                var path = OmniPaths.GetPath(dir);
                if (!Directory.Exists(path))
                {
                    await GetDataHandler().CreateDirectory(path);
                }
            }
        }

        private async Task LoadConversationsAsync()
        {
            try
            {
                var dir = OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentConversationsDirectory);
                if (!Directory.Exists(dir)) return;

                // Read straight from disk, four at a time. They used to go one by one through the file queue
                // every service shares, which is at its busiest during start-up: 334 files took 2 min 58 s
                // (live, 2026-11-11), and KliveAgent answers nothing until they are in. Nothing writes these
                // files before the service is ready, so reading them directly is safe.
                var timer = System.Diagnostics.Stopwatch.StartNew();
                var deferred = new System.Collections.Concurrent.ConcurrentBag<string>();
                await Parallel.ForEachAsync(Directory.GetFiles(dir, "*.json"),
                    new ParallelOptions { MaxDegreeOfParallelism = ConversationLoadParallelism },
                    async (file, _) =>
                    {
                        try
                        {
                            AdoptLoadedConversation(await ReadConversationFileAsync(file, attempts: 1, timeout: TimeSpan.FromSeconds(30)));
                        }
                        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException)
                        {
                            // Live 2026-11-11: a read during the start-up storm timed out and the conversation
                            // was simply missing for the whole process. It is read again in the background,
                            // so start-up does not wait on it.
                            deferred.Add(file);
                        }
                        catch (Exception ex)
                        {
                            try { await ServiceLogError(ex, $"[KliveAgent] Skipped unreadable conversation file {Path.GetFileName(file)}.", false); } catch { }
                        }
                    });

                if (conversations.Count > 0)
                {
                    await ServiceLog($"[KliveAgent] Loaded {conversations.Count} persisted conversations in {timer.Elapsed.TotalSeconds:0.0} s"
                        + (deferred.Count > 0 ? $"; {deferred.Count} slow to read, retrying in the background." : "."));
                }
                if (deferred.Count > 0) _ = Task.Run(() => RetryDeferredConversationsAsync(deferred.ToList()));
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "[KliveAgent] Error loading conversations.");
            }
        }

        /// <summary>How many conversation files are read at once at start-up.</summary>
        internal const int ConversationLoadParallelism = 4;

        /// <summary>Takes a conversation read from disk into memory, unless a newer copy is already there.</summary>
        private bool AdoptLoadedConversation(AgentConversation conv)
        {
            if (conv == null || !IsSafeIdentifier(conv.ConversationId)) return false;
            conv.Messages ??= new List<AgentMessage>();
            foreach (var message in conv.Messages)
            {
                if (string.IsNullOrWhiteSpace(message.MessageId))
                    message.MessageId = Guid.NewGuid().ToString("N");
                message.DeliveryStatus ??= "completed";
            }
            if (conversations.TryGetValue(conv.ConversationId, out var existing) && existing.LastUpdated >= conv.LastUpdated)
                return false;
            conversations[conv.ConversationId] = conv;
            return true;
        }

        /// <summary>Reads a conversation file straight from disk (not through the shared file queue and its
        /// 60 s cap), retrying a few times while the file is being replaced.</summary>
        internal static async Task<AgentConversation?> ReadConversationFileAsync(string path, int attempts = 3, TimeSpan? timeout = null)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(2));
                    string json = await File.ReadAllTextAsync(path, cts.Token).ConfigureAwait(false);
                    return JsonConvert.DeserializeObject<AgentConversation>(json);
                }
                catch (Exception) when (attempt < attempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(2 * attempt)).ConfigureAwait(false);
                }
            }
        }

        private async Task RetryDeferredConversationsAsync(List<string> files)
        {
            int recovered = 0;
            foreach (var file in files)
            {
                try
                {
                    if (AdoptLoadedConversation(await ReadConversationFileAsync(file))) recovered++;
                }
                catch (Exception ex)
                {
                    await ServiceLogError(ex, $"[KliveAgent] Skipped unreadable conversation file {Path.GetFileName(file)} after retrying.", false);
                }
            }
            if (recovered > 0)
                await ServiceLog($"[KliveAgent] Loaded {recovered} conversation(s) that were slow to read at start-up.");
        }

        /// <summary>
        /// Makes sure a conversation that exists on disk is in memory before anything writes to it. Every
        /// writer GetOrAdd's the conversation; for one that failed to load, that made an empty conversation
        /// and the next persist overwrote the file on disk with it.
        /// </summary>
        internal async Task EnsureConversationLoadedAsync(string conversationId)
        {
            if (string.IsNullOrWhiteSpace(conversationId) || !IsSafeIdentifier(conversationId)
                || conversations.ContainsKey(conversationId)) return;
            string path;
            try
            {
                path = Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentConversationsDirectory), conversationId + ".json");
            }
            catch { return; }
            if (!File.Exists(path)) return;
            try
            {
                AdoptLoadedConversation(await ReadConversationFileAsync(path));
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, $"[KliveAgent] Could not read conversation {conversationId} from disk.", false);
                // Writing an empty conversation over a file we could not read would lose it.
                throw new IOException($"Conversation {conversationId} exists on disk but could not be read; not overwriting it.", ex);
            }
        }

        private async Task<bool> PersistConversationAsync(AgentConversation conversation)
        {
            SemaphoreSlim gate = null;
            try
            {
                if (conversation == null || !IsSafeIdentifier(conversation.ConversationId))
                    throw new InvalidOperationException("Refusing to persist an invalid conversation ID.");

                gate = conversationPersistGates.GetOrAdd(
                    conversation.ConversationId, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync();
                AgentConversation snapshot;
                lock (ConversationSync(conversation.ConversationId))
                {
                    snapshot = new AgentConversation
                    {
                        ConversationId = conversation.ConversationId,
                        SourceChannel = conversation.SourceChannel,
                        LastUpdated = conversation.LastUpdated,
                        Messages = (conversation.Messages ?? new List<AgentMessage>())
                            .Select(CloneMessage)
                            .ToList(),
                        Engine = conversation.Engine,
                    };
                }
                var path = Path.Combine(
                    OmniPaths.GetPath(OmniPaths.GlobalPaths.KliveAgentConversationsDirectory),
                    $"{snapshot.ConversationId}.json");
                await GetDataHandler().SerialiseObjectToFile(path, snapshot);
                return true;
            }
            catch (Exception ex)
            {
                await ServiceLogError(ex, "[KliveAgent] Failed to persist conversation.", false);
                return false;
            }
            finally
            {
                gate?.Release();
            }
        }
    }
}
