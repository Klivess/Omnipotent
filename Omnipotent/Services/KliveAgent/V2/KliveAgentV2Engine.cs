using System.Diagnostics;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>
/// KliveAgent v2's engine (29 Nov 2026): it sets a run up, runs <see cref="V2Loop"/> and records what the run
/// learned. The one rule that differs from v1: the harness decides when a goal is finished, not a model reply.
/// A goal run ends only through finish (checked by a verifier when it says done), a question the policy lets
/// it ask, an action held for Klives, or a hard budget; a text reply is progress. v1 ended on the first reply
/// without a tool call and told the model after every clean step to "give the final text-only answer NOW", and
/// Klives had to push ("Dude you have access to a discord bot", "then fucking confirm") for work it could do.
///
/// Everything around the loop is reused: the KliveLLM tool session (append-only here, so the prompt cache
/// holds), v1's native tools, the Roslyn host, the computer, the run records and the website.
/// </summary>
internal sealed class KliveAgentV2Engine
{
    private readonly KliveAgent agent;

    public KliveAgentV2Engine(KliveAgent agent) => this.agent = agent;

    /// <summary>Hard limits per run (settings KliveAgent_V2MaxSteps, KliveAgent_V2MaxMinutes / ..BackgroundMinutes).</summary>
    internal sealed record Budgets(int MaxSteps, TimeSpan Interactive, TimeSpan Background, int TextOnlyNudges, int VerifierRefusals)
    {
        /// <summary>The longest one tool call is waited for (a script's own limit is at most 15 min).</summary>
        public TimeSpan ToolHardLimit { get; init; } = TimeSpan.FromMinutes(20);

        /// <summary>The longest one model call is waited for.</summary>
        public TimeSpan ModelHardLimit { get; init; } = TimeSpan.FromMinutes(10);
    }

    internal static readonly Budgets DefaultBudgets = new(80, TimeSpan.FromMinutes(45), TimeSpan.FromHours(6), 3, 2);

    /// <summary>Not-finished guidance for a text reply in a goal run.</summary>
    internal const string TextIsNotAnEnd =
        "[Not finished] A text reply doesn't end a task: this run ends only when you call finish. If something is still to do, take the next step with a tool now. "
        + "If it is all done, call finish with outcome done and the result ids that show it. If it truly cannot be done, call finish with outcome blocked and what you tried.";

    /// <summary>The KliveLLM tool session as v2's model: append-only (no pruning or compaction), so the prompt
    /// cache and Haiku 5.5's preserved thinking stay valid from one step to the next.</summary>
    private sealed class SessionModel : IV2Model
    {
        private readonly KliveLLM.KliveLLM llm;
        private readonly string sessionId;
        private readonly List<HFWrapper.HFTool> offered;
        private readonly bool background;
        private readonly string? fixedThinking;
        private readonly Action<KliveLLM.KliveLLM.KliveLLMResponse>? onResponse;

        public SessionModel(KliveLLM.KliveLLM llm, string sessionId, List<HFWrapper.HFTool> offered, bool background, string? fixedThinking, Action<KliveLLM.KliveLLM.KliveLLMResponse>? onResponse = null)
        {
            this.llm = llm;
            this.sessionId = sessionId;
            this.offered = offered;
            this.background = background;
            this.fixedThinking = fixedThinking;
            this.onResponse = onResponse;
        }

        public async Task<V2ModelTurn> NextAsync(CancellationToken cancellationToken)
        {
            var response = await QueryWithRetryAsync(llm, sessionId, offered, background, fixedThinking, cancellationToken);
            if (response is { Success: true })
                try { onResponse?.Invoke(response); } catch { /* the cache journal never stops a run */ }
            if (response == null || !response.Success)
                return new V2ModelTurn(false, response?.ErrorMessage ?? "no response", "", Array.Empty<HFWrapper.HFToolCall>());
            return new V2ModelTurn(true, null, response.Response ?? "", response.ToolCalls ?? new List<HFWrapper.HFToolCall>(),
                response.PromptTokens, response.CompletionTokens, response.CachedPromptTokens);
        }

        public void AppendUser(string text) => llm.AppendUserMessageToToolSession(sessionId, text);

        public void AppendToolResult(string callId, string name, string content) =>
            llm.AppendToolResult(sessionId, callId, name, content, preservePromptPrefix: true);
    }

    public async Task<AgentChatResponse> ProcessMessageAsync(
        string userMessage,
        AgentConversation conversation,
        string? senderName = null,
        Action<AgentProgressUpdate>? onProgress = null,
        CancellationToken cancellationToken = default,
        AgentChatRunControl? runControl = null,
        Action<AgentSteeringMessage>? onSteeringApplied = null,
        IReadOnlyList<AgentAttachment>? messageAttachments = null,
        bool background = false,
        KliveAgentToolProfile toolProfile = KliveAgentToolProfile.Full)
    {
        var started = Stopwatch.StartNew();
        var budgets = await LoadBudgetsAsync();
        string? fixedThinking = null;
        try { fixedThinking = await KliveAgentRunSettings.ReadFixedThinkingAsync(agent); }
        catch (Exception ex) { await agent.ServiceLogError(ex, "[KliveAgent] The thinking level could not be read; the usual one is used."); }
        var llm = agent.GetActiveServices().OfType<KliveLLM.KliveLLM>().FirstOrDefault();
        if (llm == null)
            return new AgentChatResponse
            {
                ConversationId = conversation.ConversationId, Success = false, Outcome = "failed",
                Response = "KliveLLM isn't running, so I can't think right now.", ErrorMessage = "KliveLLM unavailable.",
            };

        var runtime = agent.V2;
        runtime.WarmInBackground();
        var results = new AgentResultStore();
        var catalogTask = runtime.GetCatalogAsync(cancellationToken);   // built in the background; tools await it

        // What Klives asked for in this run, or what the task it fires was given; a "yes" to what the last run held approves that call.
        var authority = new V2RunAuthority(conversation, userMessage, senderName, background, IsKlives,
            held => runtime.RecordHeld(conversation.ConversationId, held), runControl?.FiredTask, toolProfile == KliveAgentToolProfile.Research);
        string? approval = HearKlives(senderName, userMessage, first: true);
        string? HearKlives(string? sender, string text, bool first = false) =>
            IsKlives(sender) ? authority.Hear(sender, text, runtime.TakeHeld(conversation.ConversationId)?.For(v2: true), first) : null;

        ScriptGlobals globals;
        KliveAgentScriptEngine.ScriptExecutionSession? scripts = null;
        try
        {
            var acquired = runtime.Scripts.AcquireConversationSession(conversation.ConversationId,
                () => new ScriptGlobals(agent, cancellationToken) { ConversationId = conversation.ConversationId },
                ScriptSessionOptions.Default, TimeSpan.FromMinutes(20));
            scripts = acquired.Session;
            globals = acquired.Globals;
        }
        catch (Exception)
        {
            globals = new ScriptGlobals(agent, cancellationToken) { ConversationId = conversation.ConversationId };
        }
        globals.CancellationToken = cancellationToken;
        globals.Authority = authority;
        globals.RunLedger = runControl?.Ledger;
        globals.RunControl = runControl;
        // What a task it schedules may do goes by what the run read, or the run it continues; not by who sent the message.
        authority.ReadOutside = messageAttachments is { Count: > 0 } || runControl?.ReadOutside == true;
        // Attached files, and a request that isn't Klives's own words, are outside content before the first call.
        bool startsOutside = messageAttachments is { Count: > 0 } || !IsKlives(senderName);
        var tools = new V2ToolRunner(agent, runtime, globals, scripts, results, () => authority.PolicyKinds, conversation.ConversationId, cancellationToken)
            { StartsWithOutsideContent = startsOutside };
        var offered = V2Tools.Definitions.Where(t => authority.Offers(t.function.name)).ToList();
        Task<ToolOutcome> RunTool(string name, string? args) => authority.RunAsync(name, args, tools.RunAsync);

        // Progress: every report goes to the run record, and the heartbeat repeats the current one while a step waits.
        V2RunState? live = null;
        void Send(V2RunState? state, string phase, string? note, AgentActivityEvent? activity, byte[]? frame, bool full)
        {
            if (onProgress == null) return;
            try
            {
                onProgress(new AgentProgressUpdate
                {
                    Text = full && state is { Progress.Length: > 0 } ? state.Progress.ToString() : null,
                    Scripts = full && state != null ? new List<AgentScriptResult>(state.Calls) : null,
                    Iteration = state?.Steps ?? 0,
                    Phase = phase,
                    StatusNote = note,
                    PromptTokens = state?.PromptTokens ?? 0,
                    CompletionTokens = state?.CompletionTokens ?? 0,
                    NewActivity = activity,
                    Frame = frame,
                    Ledger = full ? runControl?.Ledger?.Copy() : null,
                });
            }
            catch { /* a broken listener never stops the run */ }
        }
        var deadline = background ? budgets.Background : budgets.Interactive;
        using var heartbeat = new V2Heartbeat((phase, line) => Send(live, phase, line, null, null, full: false),
            TimeSpan.FromSeconds(10), HeartbeatStopsAt(DateTime.UtcNow, deadline, budgets));
        void Report(V2RunState state, string phase, string? note, AgentActivityEvent? activity, byte[]? frame)
        {
            live = state;
            heartbeat.Saw(phase, note ?? phase, DateTime.UtcNow);
            Send(state, phase, note, activity, frame, full: true);
        }
        Send(null, "running", "reading the request", null, null, full: false);
        heartbeat.Saw("running", "reading the request", DateTime.UtcNow);

        // What memory knows about what the request names: facts and recipes, recalled up front (bounded).
        IReadOnlyList<string> named = Array.Empty<string>();
        string recalled = "";
        try
        {
            var catalog = await catalogTask.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
            named = catalog.ServicesNamedIn(userMessage);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
        try
        {
            if (!authority.ResearchOnly)
            {
                var memories = await agent.Memory.GetAllMemoriesAsync().WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);
                recalled = V2Knowledge.Format(V2Knowledge.Rank(memories, userMessage, named).Select(x => x.Memory));
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested) { recalled = ""; }

        string sessionId = $"kliveagent-{conversation.ConversationId}-v2-{Guid.NewGuid():N}";
        string firstTurn = V2Prompt.FirstTurn(conversation, userMessage, senderName);
        if (runControl?.Ledger is { IsEmpty: false } carried)
            firstTurn += "\n\n[This continues an earlier run that was interrupted. What it had planned, done and found:]\n" + carried.Render()
                + "\nCarry on from the first step that isn't done; don't redo the done ones.";
        var preparedAttachments = await agent.Attachments.PrepareForModelAsync(messageAttachments ?? Array.Empty<AgentAttachment>(), cancellationToken);
        if (!string.IsNullOrEmpty(preparedAttachments.text)) firstTurn += "\n[Files attached to this message]\n" + preparedAttachments.text;
        if (approval != null) firstTurn += "\n\n" + approval;
        if (authority.ResearchOnly) firstTurn += "\n\n" + V2RunAuthority.ResearchNote;

        string previous = (conversation.Messages ?? new List<AgentMessage>()).LastOrDefault(m => m.Role == AgentMessageRole.User && m.Content?.Trim() != userMessage.Trim())?.Content ?? "";
        var intakeTask = V2Judge.ClassifyAsync(llm, userMessage, previous, background, cancellationToken);
        Task<V2Intake> Intake() => IntakeAsync(intakeTask, userMessage);

        V2RunState state;
        int modelCalls = 0;
        // Nothing that can throw comes between the session and the finally that drops it.
        try
        {
            llm.StartToolSession(sessionId, V2Prompt.Build(recalled, DateTime.UtcNow), LlmConsumerCatalog.Callers.KliveAgentChat);
            if (preparedAttachments.images.Count > 0)
                llm.AppendUserContentToToolSession(sessionId, firstTurn, preparedAttachments.images, keepRecentImages: 4, preservePromptPrefix: true);
            else llm.AppendUserMessageToToolSession(sessionId, firstTurn);
            state = await V2Loop.RunAsync(new V2LoopContext
            {
                Model = new SessionModel(llm, sessionId, offered, background, fixedThinking,
                    response => agent.PromptCache.Record(conversation.ConversationId, ++modelCalls, response)),
                RunTool = RunTool,
                StartsWithOutsideContent = startsOutside,
                Intake = Intake,
                Verify = async (summary, plan, views) =>
                    await V2Judge.VerifyAsync(llm, userMessage, (await Intake()).DoneWhen, summary, plan, views, cancellationToken),
                Results = results,
                Budgets = budgets,
                Background = background,
                RunControl = runControl,
                IsKlives = IsKlives,
                OnSteeringApplied = steer =>
                {
                    if (!IsKlives(steer.SenderName)) tools.NoteOutsideContent();
                    // What Klives says while it works widens what was asked; a "yes" after a held action approves it.
                    if (HearKlives(steer.SenderName, steer.Message) is { } yes) llm.AppendUserMessageToToolSession(sessionId, yes);
                    onSteeringApplied?.Invoke(steer);
                },
                AnswerForKlives = authority.AnswerForKlives,
                OnAsked = reason => runtime.RecordHeld(conversation.ConversationId, new HeldAction(null, "", reason)),
                Report = Report,
            }, cancellationToken);
        }
        finally
        {
            llm.ResetSession(sessionId);
            try { runtime.Scripts.TouchConversationSession(conversation.ConversationId); } catch { }
            await agent.ReportSkippedAsync(authority);
        }

        runControl?.Seal();
        if (!authority.ResearchOnly) await SaveKnowledgeAsync(globals, userMessage, state, named);
        try
        {
            var intake = await Intake();
            var lastRun = runtime.Goals.LastFor(conversation.ConversationId);
            runtime.SuiteByConversation.TryGetValue(conversation.ConversationId, out var suite);
            runtime.Goals.Append(V2GoalJournal.RecordOf(conversation.ConversationId, userMessage, state, intake.IsGoal, background,
                started.ElapsedMilliseconds, lastRun, DateTime.UtcNow, suite));
        }
        catch (Exception ex)
        {
            try { await agent.ServiceLog($"[KliveAgent v2] Could not record the run's goal metrics: {ex.Message}"); } catch { }
        }
        Report(state, "final", state.Outcome, null, null);
        return new AgentChatResponse
        {
            ConversationId = conversation.ConversationId,
            Response = (state.Reply ?? state.Progress.ToString()).Trim(),
            ScriptsExecuted = state.Calls,
            Success = state.Outcome is "done",
            Outcome = state.Outcome ?? "partial",
            ErrorMessage = state.Outcome switch
            {
                "done" => null,
                "failed" => "The run failed.",
                "needs_you" => "Waiting for Klives.",
                "stopped" => "Run was stopped.",
                _ => $"Ended {state.Outcome ?? "partial"}.",
            },
            PromptTokens = state.PromptTokens,
            CompletionTokens = state.CompletionTokens,
            Iterations = state.Steps,
        };
    }

    /// <summary>Saves what the run learned (facts) and, for a goal done with code or an action, the recipe.
    /// Never fails the run: a memory that can't be written is logged and dropped.</summary>
    private async Task SaveKnowledgeAsync(ScriptGlobals globals, string request, V2RunState state, IReadOnlyList<string> named)
    {
        try
        {
            foreach (var item in V2Knowledge.FromRun(request, state, named))
            {
                if (item.Type == "shortcut") await globals.SaveShortcut(item.Title ?? "Recipe", item.Content, item.Tags);
                else await agent.Memory.SaveMemoryAsync(item.Content, item.Tags, "agent", 3, item.Type);
            }
        }
        catch (Exception ex)
        {
            try { await agent.ServiceLog($"[KliveAgent v2] Could not save what a run learned: {ex.Message}"); } catch { }
        }
    }

    /// <summary>When the heartbeat stops: past the last step a run can start, which begins just before the deadline
    /// and may take a whole model call or tool call. Stopping sooner has the stall watchdog kill a healthy run.</summary>
    internal static DateTime HeartbeatStopsAt(DateTime startUtc, TimeSpan deadline, Budgets budgets) =>
        startUtc + deadline + budgets.ModelHardLimit + budgets.ToolHardLimit + TimeSpan.FromMinutes(5);

    /// <summary>Whether a message's sender is Klives: the owner's profile on the website, or his own name as Discord,
    /// talk mode and the goal suite send it. Another person's profile is not, nor is a service.</summary>
    internal bool IsKlives(string? sender) =>
        IsKlives(sender, agent.GetActiveServices().OfType<Profiles.KMProfileManager>().FirstOrDefault()?.Profiles
            .Select(p => (p.Name, p.IsOwner)));

    internal static bool IsKlives(string? sender, IEnumerable<(string Name, bool Owner)>? profiles)
    {
        string name = (sender ?? "").Trim();
        if (name.Length == 0) return false;
        var named = (profiles ?? Array.Empty<(string, bool)>()).Where(p => string.Equals(p.Name?.Trim(), name, StringComparison.OrdinalIgnoreCase)).ToList();
        return named.Count > 0 ? named.Any(p => p.Owner) : name.Equals("Klives", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<V2Intake> IntakeAsync(Task<V2Intake> intakeTask, string message)
    {
        try { return await intakeTask.WaitAsync(TimeSpan.FromSeconds(15)); }
        catch { return V2Judge.Heuristic(message); }
    }

    private async Task<Budgets> LoadBudgetsAsync()
    {
        try
        {
            int steps = await agent.GetIntOmniSetting("KliveAgent_V2MaxSteps", DefaultBudgets.MaxSteps);
            int minutes = await agent.GetIntOmniSetting("KliveAgent_V2MaxMinutes", (int)DefaultBudgets.Interactive.TotalMinutes);
            int backgroundMinutes = await agent.GetIntOmniSetting("KliveAgent_V2MaxBackgroundMinutes", (int)DefaultBudgets.Background.TotalMinutes);
            return DefaultBudgets with
            {
                MaxSteps = Math.Clamp(steps, 5, 500),
                Interactive = TimeSpan.FromMinutes(Math.Clamp(minutes, 2, 24 * 60)),
                Background = TimeSpan.FromMinutes(Math.Clamp(backgroundMinutes, 5, 48 * 60)),
            };
        }
        catch
        {
            return DefaultBudgets;
        }
    }

    private static async Task<KliveLLM.KliveLLM.KliveLLMResponse?> QueryWithRetryAsync(KliveLLM.KliveLLM llm, string sessionId, List<HFWrapper.HFTool> offered, bool background, string? fixedThinking, CancellationToken cancellationToken)
    {
        KliveLLM.KliveLLM.KliveLLMResponse? last = null;
        for (int attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                last = await llm.QueryToolSessionAsync(sessionId, offered, maxTokensOverride: 16_000,
                    cancellationToken: cancellationToken, thinkingOverride: "medium",
                    compactAboveTokensOverride: 0, compactProtectPrefixMessages: 1,
                    workClass: background ? AIRouterWorkClass.Agent : AIRouterWorkClass.Interactive,
                    caller: LlmConsumerCatalog.Callers.KliveAgentChat, fixedThinking: fixedThinking);
                if (last.Success) return last;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (RemoteLLMException ex) when (!ex.IsRetryable)
            {
                return new KliveLLM.KliveLLM.KliveLLMResponse { Success = false, ErrorMessage = ex.Message };
            }
            catch (Exception ex)
            {
                last = new KliveLLM.KliveLLM.KliveLLMResponse { Success = false, ErrorMessage = ex.Message };
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, 2 * attempt * attempt)), cancellationToken);
        }
        return last;
    }

    /// <summary>One line naming a call, for the run record and the activity feed (a script is its code).</summary>
    internal static string Describe(string tool, string? args)
    {
        var a = V2Loop.Args(args);
        if (tool == V2Tools.RunCSharp) return (string?)a["code"] ?? "";
        string detail = tool switch
        {
            V2Tools.CallRoute => $"{a["method"] ?? "GET"} {a["path"]}" + (a["query"] is JObject q && q.Count > 0 ? " " + q.ToString(Formatting.None) : "")
                                 + (a["body"] is JToken body && body.Type != JTokenType.Null ? " " + body.ToString(Formatting.None) : ""),
            V2Tools.Shell => $"{a["target"] ?? "host"}: {a["command"]}",
            V2Tools.Find => (string?)a["query"] ?? "",
            V2Tools.Describe => (string?)a["id"] ?? "",
            V2Tools.Computer => $"{a["tool"]} {(a["args"] as JObject)?.ToString(Formatting.None)}",
            _ => a.ToString(Formatting.None),
        };
        if (detail.Length > 300) detail = detail[..300] + "…";
        return $"{tool} {detail}";
    }

    internal static string FormatElapsed(TimeSpan elapsed) =>
        elapsed.TotalSeconds < 60 ? $"{elapsed.TotalSeconds:0} s" : elapsed.TotalMinutes < 60 ? $"{(int)elapsed.TotalMinutes} min {elapsed.Seconds} s" : $"{(int)elapsed.TotalHours} h {elapsed.Minutes} min";
}
