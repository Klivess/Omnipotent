using System.Diagnostics;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Omnipotent.Services.KliveAgent.Models;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>The model side of a run: the next turn of the session, and what to append to it.</summary>
internal interface IV2Model
{
    Task<V2ModelTurn> NextAsync(CancellationToken cancellationToken);
    void AppendUser(string text);
    void AppendToolResult(string callId, string name, string content);
}

internal sealed record V2ModelTurn(bool Success, string? Error, string Text, IReadOnlyList<HFWrapper.HFToolCall> Calls,
    int PromptTokens = 0, int CompletionTokens = 0, int CachedTokens = 0);

/// <summary>A run as it goes: what it called, its plan, its counters, and how it ended.</summary>
internal sealed class V2RunState
{
    public readonly List<AgentScriptResult> Calls = new();
    public readonly List<string> Plan = new();
    public readonly Dictionary<int, (string Status, string? Note)> StepStatus = new();
    public readonly Dictionary<string, int> FailingSignatures = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Walls = new(StringComparer.Ordinal);
    /// <summary>What each stored result came from (tool and arguments), so a finished goal's cited calls can be saved as a recipe.</summary>
    public readonly Dictionary<string, (string Tool, string Args, bool Success)> CallsById = new(StringComparer.OrdinalIgnoreCase);
    public readonly List<string> Evidence = new();
    public readonly List<string> Learned = new();
    /// <summary>Results that carry text from outside (pages, mail, files, the desktop): shown fenced as data, and
    /// what the run learned is not recalled into later runs unreviewed.</summary>
    public readonly HashSet<string> OutsideResults = new(StringComparer.OrdinalIgnoreCase);
    public bool ReadOutsideContent;
    public readonly StringBuilder Progress = new();
    public int PromptTokens, CompletionTokens, CachedTokens, Steps, TextOnlyNudges, VerifierRefusals, StepsWithoutEvidence;
    public string? Outcome;
    public string? Reply;

    public string RenderPlan()
    {
        if (Plan.Count == 0) return "";
        var sb = new StringBuilder();
        for (int i = 0; i < Plan.Count; i++)
        {
            var status = StepStatus.TryGetValue(i + 1, out var s) ? s : ("open", null);
            sb.Append(i + 1).Append(". [").Append(status.Item1).Append("] ").Append(Plan[i]);
            if (!string.IsNullOrWhiteSpace(status.Item2)) sb.Append(" — ").Append(status.Item2);
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    public IReadOnlyList<int> OpenSteps() =>
        Enumerable.Range(1, Plan.Count).Where(n => !StepStatus.ContainsKey(n) || StepStatus[n].Status == "open").ToList();

    public void Say(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (Progress.Length > 0) Progress.AppendLine().AppendLine();
        Progress.Append(text.Trim());
    }

    public string WithProgress(string tail) => (Progress.Length > 0 ? Progress + "\n\n" : "") + tail;
}

/// <summary>Everything the loop needs, injected, so it runs the same against the live model and in tests.</summary>
internal sealed class V2LoopContext
{
    public required IV2Model Model { get; init; }
    public required Func<string, string?, Task<ToolOutcome>> RunTool { get; init; }
    public required Func<Task<V2Intake>> Intake { get; init; }
    public required Func<string, string, IReadOnlyList<string>, Task<V2Verdict>> Verify { get; init; }
    public required AgentResultStore Results { get; init; }
    public required KliveAgentV2Engine.Budgets Budgets { get; init; }
    public bool Background { get; init; }
    /// <summary>Whether outside text came with the request itself (files attached to it, a brief that quotes scraped text).</summary>
    public bool StartsWithOutsideContent { get; init; }
    public AgentChatRunControl? RunControl { get; init; }
    public Action<AgentSteeringMessage>? OnSteeringApplied { get; init; }
    /// <summary>Whether a steering message's sender is Klives. What anyone else sends is outside text, shown under their name.</summary>
    public Func<string?, bool>? IsKlives { get; init; }
    public Action<string>? OnSteeringText { get; init; }
    public Action<string>? OnHeld { get; init; }
    /// <summary>The answer to ask_klives (its reason, the question) when nobody is waiting on the run, which then goes on; null to ask him.</summary>
    public Func<string, string, string?>? AnswerForKlives { get; init; }
    /// <summary>ask_klives ended the run with a question; the argument is its reason.</summary>
    public Action<string>? OnAsked { get; init; }
    public Action<V2RunState, string, string?, AgentActivityEvent?, byte[]?>? Report { get; init; }
}

/// <summary>
/// The v2 run loop. A goal run ends only through finish (a done is checked against the plan and by the
/// verifier), ask_klives for one of Klives's reasons, an action the policy holds for him, or a hard budget.
/// A text reply in a goal run is progress, followed by "a text reply doesn't end a task".
/// </summary>
internal static class V2Loop
{
    public static async Task<V2RunState> RunAsync(V2LoopContext ctx, CancellationToken cancellationToken)
    {
        var state = new V2RunState { ReadOutsideContent = ctx.StartsWithOutsideContent };
        var started = Stopwatch.StartNew();
        var deadline = ctx.Background ? ctx.Budgets.Background : ctx.Budgets.Interactive;

        // A run that continues an interrupted one starts with that run's plan, done steps included.
        if (ctx.RunControl?.Ledger is { IsEmpty: false } carried)
        {
            var copy = carried.Copy();
            state.ReadOutsideContent = true;   // its notes can quote what that run read
            for (int i = 0; i < copy.Steps.Count; i++)
            {
                state.Plan.Add(copy.Steps[i].Text);
                if (copy.Steps[i].Done) state.StepStatus[i + 1] = ("done", copy.Steps[i].Note);
            }
        }
        void Report(string phase, string? note, AgentActivityEvent? activity = null, byte[]? frame = null)
        {
            try { ctx.Report?.Invoke(state, phase, note, activity, frame); } catch { }
        }

        void ApplySteering(IEnumerable<AgentSteeringMessage> messages)
        {
            foreach (var steer in messages)
            {
                bool his = ctx.IsKlives?.Invoke(steer.SenderName) ?? true;
                if (!his) state.ReadOutsideContent = true;
                string who = his ? "Klives" : string.IsNullOrWhiteSpace(steer.SenderName) || steer.SenderName.Trim().Equals("Klives", StringComparison.OrdinalIgnoreCase)
                    ? "Someone else" : steer.SenderName.Trim();
                ctx.Model.AppendUser($"[{who}, while you work] {steer.Message}");
                ctx.OnSteeringText?.Invoke(steer.Message);
                try { ctx.OnSteeringApplied?.Invoke(steer); } catch { }
            }
        }

        // The run is about to end: close steering first, waiting out a message still being saved (as v1 does).
        // Steering that raced the ending is Klives talking, so it is applied and the run goes on; a "yes" to a
        // held action is his approval.
        async Task<bool> SteeredAtTheEndAsync()
        {
            if (ctx.RunControl == null) return false;
            while (!ctx.RunControl.TrySeal(out var late))
            {
                if (late.Count > 0)
                {
                    ApplySteering(late);
                    state.Outcome = null;
                    state.Reply = null;
                    return true;
                }
                await Task.Delay(25, cancellationToken);
            }
            return false;
        }

        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (state.Steps >= ctx.Budgets.MaxSteps || started.Elapsed > deadline)
                {
                    state.Outcome = "partial";
                    state.Reply = state.WithProgress($"_(Stopped at this run's limit: {state.Steps} steps, {KliveAgentV2Engine.FormatElapsed(started.Elapsed)}.)_"
                        + (state.Plan.Count > 0 ? "\n" + state.RenderPlan() : ""));
                    break;
                }

                ApplySteering(ctx.RunControl?.Drain() ?? new List<AgentSteeringMessage>());

                state.Steps++;
                Report("thinking", $"thinking (step {state.Steps})");
                var limit = ctx.Budgets.ModelHardLimit;
                var turn = await WithinAsync(ctx.Model.NextAsync(cancellationToken), limit,
                    () => new V2ModelTurn(false, $"no answer within {KliveAgentV2Engine.FormatElapsed(limit)}", "", Array.Empty<HFWrapper.HFToolCall>()), cancellationToken);
                if (!turn.Success)
                {
                    state.Outcome = "failed";
                    state.Reply = state.WithProgress($"_(The model didn't answer: {turn.Error ?? "no response"}. Send the message again to retry.)_");
                    break;
                }
                state.PromptTokens += turn.PromptTokens;
                state.CompletionTokens += turn.CompletionTokens;
                state.CachedTokens += turn.CachedTokens;

                string text = (turn.Text ?? "").Trim();
                if (text.Length > 0)
                {
                    state.Say(text);
                    Report("running", null, new AgentActivityEvent { Iteration = state.Steps, Kind = "think", Text = text.Length > 200 ? text[..200] + "…" : text });
                }

                if (turn.Calls.Count == 0)
                {
                    var intake = await ctx.Intake();
                    if (!intake.IsGoal && !KliveAgentBrain.LooksLikeUnfinishedTaskReply(text, taskMode: false))
                    {
                        state.Outcome = "done";
                        state.Reply = text.Length > 0 ? text : "…";
                        if (await SteeredAtTheEndAsync()) continue;
                        break;
                    }
                    if (state.TextOnlyNudges < ctx.Budgets.TextOnlyNudges)
                    {
                        state.TextOnlyNudges++;
                        ctx.Model.AppendUser(KliveAgentV2Engine.TextIsNotAnEnd);
                        continue;
                    }
                    state.Outcome = "partial";
                    state.Reply = state.WithProgress("_(Ended without finishing: it kept replying without acting.)_");
                    if (await SteeredAtTheEndAsync()) continue;
                    break;
                }

                bool ended = false, anyEvidence = false;
                int endedAt = -1;
                for (int callIndex = 0; callIndex < turn.Calls.Count && !ended; callIndex++)
                {
                    var call = turn.Calls[callIndex];
                    endedAt = callIndex;
                    string name = call.function?.name ?? "";
                    string args = call.function?.arguments ?? "{}";
                    string callId = string.IsNullOrWhiteSpace(call.id) ? "call_" + Guid.NewGuid().ToString("N")[..10] : call.id;
                    switch (name)
                    {
                        case V2Tools.Finish:
                        {
                            var (accepted, message) = await FinishAsync(ctx, state, args);
                            ctx.Model.AppendToolResult(callId, name, message);
                            ended = accepted;
                            break;
                        }
                        case V2Tools.AskKlives:
                        {
                            var a = Args(args);
                            string reason = ((string?)a["reason"] ?? "").Trim().ToLowerInvariant();
                            string question = ((string?)a["question"] ?? "").Trim();
                            if (ActionPolicy.MayAsk(reason) && question.Length > 0 && ctx.AnswerForKlives?.Invoke(reason, question) is { } answer)
                                ctx.Model.AppendToolResult(callId, name, answer);
                            else if (ActionPolicy.MayAsk(reason) && question.Length > 0)
                            {
                                ctx.Model.AppendToolResult(callId, name, "Asked. The run waits for his answer.");
                                state.Outcome = "needs_you";
                                state.Reply = state.WithProgress(question);
                                ctx.OnAsked?.Invoke(reason);
                                ended = true;
                            }
                            else ctx.Model.AppendToolResult(callId, name,
                                "Not asked: Klives's request is your approval for this. Decide and act. ask_klives is only for delete, spend, message_unnamed, human_check or credential.");
                            break;
                        }
                        case V2Tools.Plan:
                        {
                            var steps = (Args(args)["steps"] as JArray)?.Select(t => t.ToString().Trim()).Where(s => s.Length > 0).ToList() ?? new List<string>();
                            state.Plan.Clear();
                            state.Plan.AddRange(steps);
                            state.StepStatus.Clear();
                            ctx.RunControl?.Ledger?.SetPlan(steps);
                            ctx.Model.AppendToolResult(callId, name, steps.Count == 0 ? "A plan needs steps." : "Plan set:\n" + state.RenderPlan());
                            Report("running", "planned", new AgentActivityEvent { Iteration = state.Steps, Kind = "plan", Text = $"{steps.Count} steps" });
                            break;
                        }
                        case V2Tools.Step:
                        {
                            var a = Args(args);
                            int number = a["number"]?.Type == JTokenType.Integer ? (int)a["number"]! : int.TryParse((string?)a["number"], out int n) ? n : 0;
                            string status = ((string?)a["status"] ?? "done").Trim().ToLowerInvariant();
                            if (status is not ("done" or "blocked" or "skipped")) status = "done";
                            string? stepNote = (string?)a["note"];
                            if (number < 1 || number > state.Plan.Count)
                                ctx.Model.AppendToolResult(callId, name, $"There is no step {number}." + (state.Plan.Count > 0 ? " The plan:\n" + state.RenderPlan() : " Call plan first."));
                            else
                            {
                                state.StepStatus[number] = (status, stepNote);
                                if (status == "done") ctx.RunControl?.Ledger?.MarkDone(number, stepNote);
                                ctx.Model.AppendToolResult(callId, name, "Updated:\n" + state.RenderPlan());
                            }
                            break;
                        }
                        default:
                        {
                            Report("running", $"running {name}", new AgentActivityEvent { Iteration = state.Steps, Kind = "tool", Text = KliveAgentV2Engine.Describe(name, args) });
                            var toolLimit = ctx.Budgets.ToolHardLimit;
                            var toolTimer = Stopwatch.StartNew();
                            var outcome = await WithinAsync(ctx.RunTool(name, args), toolLimit,
                                () => new ToolOutcome(false, $"{name} didn't return within {KliveAgentV2Engine.FormatElapsed(toolLimit)}, so the run stopped waiting for it "
                                    + "(it may still finish on its own). Take a smaller step, run it in the background, or use another approach.", toolTimer.ElapsedMilliseconds),
                                cancellationToken);
                            // Nobody waits on a background run, so these checks refuse there and the run goes on.
                            if (ctx.Background && outcome is { HeldReason: { } refused, HoldsOnlyInteractive: true })
                                outcome = outcome with
                                {
                                    HeldReason = null,
                                    Text = $"Not run: {refused}. Carry on without it: do what the request asked for, and say in your summary if this still needs doing.",
                                };
                            var stored = ctx.Results.Add(name, outcome.Success, outcome.Text, outcome.ElapsedMs);
                            state.CallsById[stored.Id] = (name, args, outcome.Success);
                            string view = ctx.Results.View(stored);
                            if (outcome.OutsideContent || ShowsOutsideResult(state, name, args))
                            {
                                state.ReadOutsideContent = true;
                                state.OutsideResults.Add(stored.Id);
                                view = V2Prompt.AsData(view);
                            }
                            var shown = outcome.Script ?? new AgentScriptResult
                            {
                                Code = KliveAgentV2Engine.Describe(name, args),
                                Output = outcome.Text.Length > 20_000 ? outcome.Text[..20_000] + "…" : outcome.Text,
                                Success = outcome.Success,
                                ErrorMessage = outcome.Success ? null : FirstLine(outcome.Text),
                                ExecutionTimeMs = outcome.ElapsedMs,
                                FailureKind = outcome.Success ? null : outcome.HeldReason != null ? "held" : "runtime",
                            };
                            shown.OutsideText = state.OutsideResults.Contains(stored.Id);
                            state.Calls.Add(shown);
                            if (outcome.Success) anyEvidence = true;

                            if (outcome.HeldReason != null)
                            {
                                ctx.OnHeld?.Invoke(outcome.HeldReason);
                                ctx.Model.AppendToolResult(callId, name, view);
                                state.Outcome = "needs_you";
                                state.Reply = state.WithProgress($"I need your OK before I do this: {KliveAgentV2Engine.Describe(name, args)}. "
                                    + $"Reason: {outcome.HeldReason}. Say yes and I'll do it.");
                                ended = true;
                                break;
                            }
                            ctx.Model.AppendToolResult(callId, name, view + NoProgressNote(state, name, args, outcome));
                            Report("running", null, new AgentActivityEvent
                            {
                                Iteration = state.Steps,
                                Kind = outcome.Success ? "action" : "error",
                                Text = $"{name} {(outcome.Success ? "ok" : "error")} ({outcome.ElapsedMs} ms)",
                            }, outcome.Frame);
                            break;
                        }
                    }
                }

                // Every tool_use must be answered: calls after an ending one get a short result.
                if (ended)
                {
                    foreach (var skipped in turn.Calls.Skip(endedAt + 1))
                        if (!string.IsNullOrWhiteSpace(skipped.id))
                            ctx.Model.AppendToolResult(skipped.id, skipped.function?.name ?? "", "Not run: the run ended before this call.");

                    if (await SteeredAtTheEndAsync()) continue;
                    break;
                }

                state.StepsWithoutEvidence = anyEvidence ? 0 : state.StepsWithoutEvidence + 1;
                var runNote = new StringBuilder($"[Run] step {state.Steps} of at most {ctx.Budgets.MaxSteps}, {KliveAgentV2Engine.FormatElapsed(started.Elapsed)} so far.");
                if (state.Plan.Count > 0) runNote.Append("\nPlan:\n").Append(state.RenderPlan());
                if (state.StepsWithoutEvidence >= 6)
                    runNote.Append("\nSix steps without a result that moved this on. Change approach: find, then a route, an op, C# against the live object, shell or the desktop.");
                ctx.Model.AppendUser(runNote.ToString());
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            state.Outcome = "stopped";
            state.Reply = state.WithProgress($"_(Stopped after {KliveAgentV2Engine.FormatElapsed(started.Elapsed)}.)_");
        }
        return state;
    }

    /// <summary>read_result or inspect of a result that came from outside shows the same outside text.</summary>
    private static bool ShowsOutsideResult(V2RunState state, string name, string args)
    {
        if (name is not (V2Tools.ReadResult or V2Tools.Inspect)) return false;
        var a = Args(args);
        string id = ((string?)(name == V2Tools.ReadResult ? a["id"] : a["target"]) ?? "").Trim();
        return id.Length > 0 && state.OutsideResults.Contains(id);
    }

    /// <summary>finish: blocked/failed is accepted once something was tried; done needs the plan's steps closed and
    /// the verifier's agreement (after two refusals it ends as partial, naming what's missing).</summary>
    internal static async Task<(bool Accepted, string Message)> FinishAsync(V2LoopContext ctx, V2RunState state, string args)
    {
        var a = Args(args);
        string outcome = ((string?)a["outcome"] ?? "done").Trim().ToLowerInvariant();
        string summary = ((string?)a["summary"] ?? "").Trim();
        var evidence = (a["evidence"] as JArray)?.Select(t => t.ToString().Trim()).Where(s => s.Length > 0).ToList() ?? new List<string>();
        var learned = (a["learned"] as JArray)?.Select(t => t.ToString().Trim()).Where(s => s.Length > 0).ToList() ?? new List<string>();
        if (summary.Length == 0) return (false, "finish needs a summary of what you did and found.");

        void Accept(string how, string reply)
        {
            state.Outcome = how;
            state.Reply = reply;
            state.Evidence.Clear();
            state.Evidence.AddRange(evidence);
            state.Learned.Clear();
            state.Learned.AddRange(learned);
        }

        if (outcome is "blocked" or "failed")
        {
            if (state.Calls.Count == 0)
                return (false, "You haven't tried anything yet. Search with find, try a route, an op or C# against the live object, then finish if it's truly blocked.");
            Accept(outcome, summary);
            return (true, "Ended as " + outcome + ".");
        }

        // Talk needs no proof: a chat message that ends with finish is just the reply.
        var intake = await ctx.Intake();
        if (!intake.IsGoal)
        {
            Accept("done", summary);
            return (true, "Finished.");
        }

        var open = state.OpenSteps();
        if (open.Count > 0 && state.VerifierRefusals < ctx.Budgets.VerifierRefusals)
        {
            state.VerifierRefusals++;
            return (false, $"Steps {string.Join(", ", open)} of your plan are still open. Do them, or mark them blocked or skipped with step, then finish.");
        }

        var views = evidence.Select(id => ctx.Results.Get(id)).Where(r => r != null).Select(r => ctx.Results.View(r!)).ToList();
        if (views.Count == 0) views = ctx.Results.All.Where(r => r.Success).TakeLast(3).Select(ctx.Results.View).ToList();
        var verdict = await ctx.Verify(summary, state.RenderPlan(), views);
        if (!verdict.Done && state.VerifierRefusals < ctx.Budgets.VerifierRefusals)
        {
            state.VerifierRefusals++;
            return (false, $"Not accepted as done: {verdict.Missing ?? "the results don't show it yet"}. Do that, then finish again (or finish blocked with the reason).");
        }
        Accept(verdict.Done ? "done" : "partial", verdict.Done ? summary : summary + $"\n\n_(Not fully done: {verdict.Missing ?? "the results don't show all of it"})_");
        return (true, "Finished.");
    }

    internal static string NoProgressNote(V2RunState state, string tool, string args, ToolOutcome outcome)
    {
        if (outcome.Success) return "";
        string signature = tool + "|" + args;
        int same = state.FailingSignatures[signature] = state.FailingSignatures.GetValueOrDefault(signature) + 1;
        int wall = 0;
        if (outcome.WallKey != null) wall = state.Walls[outcome.WallKey] = state.Walls.GetValueOrDefault(outcome.WallKey) + 1;
        if (wall >= 3)
            return $"\n[The same refusal three times ({outcome.WallKey}). That approach is exhausted for this run: use a different route, the desktop browser, or C#, or finish blocked.]";
        if (same >= 3)
            return "\n[This exact call has now failed three times. Don't repeat it: describe what you're calling, try another route or op, or C# against the live object.]";
        return "";
    }

    /// <summary>Awaits a step for at most <paramref name="limit"/>; past it the step is abandoned (its later fault observed) and the fallback stands.</summary>
    internal static async Task<T> WithinAsync<T>(Task<T> task, TimeSpan limit, Func<T> onTimeout, CancellationToken cancellationToken)
    {
        if (limit <= TimeSpan.Zero) return await task;
        try
        {
            return await task.WaitAsync(limit, cancellationToken);
        }
        catch (TimeoutException)
        {
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return onTimeout();
        }
    }

    internal static JObject Args(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JObject();
        try { return JToken.Parse(json) as JObject ?? new JObject(); }
        catch (JsonException) { return new JObject(); }
    }

    private static string FirstLine(string text)
    {
        string line = (text ?? "").Split('\n').FirstOrDefault()?.Trim() ?? "";
        return line.Length > 300 ? line[..300] + "…" : line;
    }
}
