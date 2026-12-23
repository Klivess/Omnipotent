using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge;

/// <summary>Something a Steward has to show: a finished milestone, a file, an outside action, a result.</summary>
public sealed class StoryMadeItem
{
    /// <summary>milestone · highlight · file · action</summary>
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTime At { get; set; }
    /// <summary>How many like things this stands for ("14 emails sent").</summary>
    public int Count { get; set; } = 1;
    public string? By { get; set; }
    /// <summary>A picture that can be loaded from /demiurge/artifacts/get, or null.</summary>
    public string? ArtifactID { get; set; }
    /// <summary>A file on the Steward volume, loaded from /demiurge/files/download.</summary>
    public string? FilePath { get; set; }
    public string? MimeType { get; set; }
}

public sealed class StoryMilestone
{
    /// <summary>For links and commands only; the page shows the title.</summary>
    public string MilestoneID { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Status { get; set; } = "";
    public string? Owner { get; set; }
    public string? OwnerAgentID { get; set; }
    public List<string> After { get; set; } = new();
    public string? Obstacle { get; set; }
    public DateTime? ReachedAt { get; set; }
    public DateTime? ExpectedAt { get; set; }
    /// <summary>target (the plan states this date) · pace (an estimate from progress so far)</summary>
    public string? ExpectedBasis { get; set; }
    /// <summary>The plan's own words, when they are not a date.</summary>
    public string? Target { get; set; }
    public bool Overdue { get; set; }
    public string? ArtifactID { get; set; }
}

public sealed class StoryProgress
{
    public string Name { get; set; } = "";
    public double Value { get; set; }
    public double Target { get; set; }
    public string Format { get; set; } = "Count";
    public string? Unit { get; set; }
    /// <summary>0–100, or null when lower is better: a share of the way is not defined there.</summary>
    public double? Percent { get; set; }
    public DateTime? ObservedAt { get; set; }
    public bool Stale { get; set; }
}

public sealed class StoryNow
{
    public string Text { get; set; } = "";
    public DateTime? Since { get; set; }
    public string? By { get; set; }
    /// <summary>The newest screenshot still kept, and when it was taken.</summary>
    public string? ArtifactID { get; set; }
    public DateTime? PictureAt { get; set; }
    public List<string> Next { get; set; } = new();
}

public sealed class StewardStoryView
{
    public string StewardID { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTime GeneratedAt { get; set; }
    public string Summary { get; set; } = "";
    /// <summary>commander · plan · goal: who the words come from.</summary>
    public string SummarySource { get; set; } = "";
    public DateTime? SummaryAt { get; set; }
    public List<StewardStrategyMove> Strategy { get; set; } = new();
    public string StrategySource { get; set; } = "";
    public DateTime? StrategyAt { get; set; }
    public StoryProgress? Progress { get; set; }
    public StoryNow Now { get; set; } = new();
    public List<StoryMilestone> Milestones { get; set; } = new();
    /// <summary>When the last milestone is expected, when every one before it has a date.</summary>
    public DateTime? ExpectedFinishAt { get; set; }
    public List<StoryMadeItem> Made { get; set; } = new();
    public int MadeTotal { get; set; }
    public List<string> WaitingForKlives { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
}

public sealed record StoryAgent(string AgentID, string Name, string State, DateTime? NextWakeAt);
public sealed record StoryStone(string Title, string Status);

/// <summary>
/// Joins what a Steward has done, is doing and plans to do into one story, from records that already
/// exist (plan, steps, external actions, files, observables) plus the few lines the Commander writes.
/// </summary>
public sealed class StewardStoryService(Demiurge parent)
{
    public const int MaxMade = 60;
    private static readonly TimeSpan MadeLifetime = TimeSpan.FromSeconds(60);
    private const int ActionPicturesPerDay = 4;

    private sealed record MadeCache(DateTime At, List<StoryMadeItem> Items);
    private readonly ConcurrentDictionary<string, MadeCache> made = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> refreshing = new(StringComparer.Ordinal);

    public StewardStoryView Get(Steward steward)
    {
        CacheDeps.MarkUncacheable("Steward story contains live agent state");
        var now = DateTime.UtcNow;
        string id = steward.StewardID;
        var view = new StewardStoryView { StewardID = id, Name = steward.Name, Status = steward.Status.ToString(), GeneratedAt = now };
        var record = new StewardStoryRecord();
        Part(view, "summary", () => record = parent.Stories.Get(id));
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Part(view, "agent names", () => names = AgentNames(id));

        GrandPlanVersion? plan = null;
        Part(view, "plan", () =>
        {
            var doc = parent.GrandPlans.Get(id);
            plan = CurrentPlan(doc);
            view.Milestones = BuildMilestones(plan, PlanStart(doc, steward), now, IsRunning(steward), names,
                artifactID => parent.Artifacts.HasBytes(id, artifactID));
            var open = view.Milestones.Where(m => m.Status != nameof(MilestoneStatus.Done)).ToList();
            if (open.Count > 0 && open.All(m => m.ExpectedAt.HasValue)) view.ExpectedFinishAt = open.Max(m => m.ExpectedAt);
        });
        (view.Summary, view.SummarySource, view.SummaryAt) = Standing(record, plan, steward);
        (view.Strategy, view.StrategySource, view.StrategyAt) = Strategy(record, plan);
        Part(view, "progress", () => view.Progress = BuildProgress(steward, record, parent.Observables.List(id), now));
        Part(view, "current work", () => view.Now = BuildNow(id, names));
        Part(view, "results", () =>
        {
            var all = Made(id, names);
            view.MadeTotal = all.Count;
            view.Made = all.Take(MaxMade).ToList();
        });
        Part(view, "decisions", () => view.WaitingForKlives = parent.Gates.ListPending(id).OrderBy(g => g.CreatedAt).Select(g => g.Title).ToList());
        return view;
    }

    private void Part(StewardStoryView view, string what, Action read)
    {
        // One unreadable record costs its own part of the story, never the whole page.
        try { read(); }
        catch (Exception ex)
        {
            view.Warnings.Add(what);
            try { _ = parent.ServiceLogError(ex, $"Demiurge story: {what} failed for {view.Name}"); } catch { }
        }
    }

    // ── fleet map ──

    /// <summary>Fills the map fields of one overview row. Cheap: nothing here walks the event log.</summary>
    public void Describe(Steward steward, OverviewSteward row, DateTime now)
    {
        string id = steward.StewardID;
        var record = parent.Stories.Get(id);
        var doc = parent.GrandPlans.Get(id);
        var plan = CurrentPlan(doc);
        var names = AgentNames(id);
        (row.Summary, row.SummarySource, _) = Standing(record, plan, steward);
        var milestones = plan?.Content?.Milestones ?? new();
        row.Milestones = StewardStoryTimeline.InRoadOrder(milestones).Select(m => new StoryStone(m.Title, StatusOf(m))).ToList();
        var timing = StewardStoryTimeline.Estimate(milestones, PlanStart(doc, steward), WrittenAt(plan, steward), now, IsRunning(steward));
        var open = milestones.Where(m => m.Status != MilestoneStatus.Done).Select(m => timing[m.ID].ExpectedAt).ToList();
        row.ExpectedFinishAt = open.Count > 0 && open.All(at => at.HasValue) ? open.Max() : null;
        row.Progress = BuildProgress(steward, record, parent.Observables.List(id), now);
        row.Agents = Agents(steward, now);
        var all = MadeOrQueue(id, names);
        row.LatestMade = all.FirstOrDefault(m => m.ArtifactID != null) ?? all.FirstOrDefault();
        row.MadeTotal = all.Count;
    }

    private List<StoryAgent> Agents(Steward steward, DateTime now)
    {
        bool running = IsRunning(steward);
        var settings = parent.Settings.Get(steward.StewardID);
        return parent.SubAgents.ListActive(steward.StewardID).Select(agent =>
        {
            bool commander = StewardSubAgentManager.IsCommander(agent);
            string name = NameOf(agent);
            bool awake = commander ? parent.CommanderRunner.HasLiveWake(steward.StewardID)
                : parent.SubAgentRunner.IsAwake(steward.StewardID, agent.AgentID);
            if (awake) return new StoryAgent(agent.AgentID, name, "working", null);
            if (!running) return new StoryAgent(agent.AgentID, name, "stopped", null);
            if (parent.WakeAdmission.IsDeferred(steward.StewardID, commander ? StewardWakeAdmission.CommanderAgentID : agent.AgentID))
                return new StoryAgent(agent.AgentID, name, "waiting", null);
            if (!commander && agent.MissionKind == StewardAgentMissionKind.Task && agent.WorkStatus == StewardAgentWorkStatus.Completed)
                return new StoryAgent(agent.AgentID, name, "done", null);
            DateTime? next = null;
            if (commander) next = agent.LastWakeAt + StewardSchedule.CommanderKeepalive;
            else if (settings.WorkerHeartbeatEnabled)
                next = (agent.LastWakeAt ?? agent.CreatedAt) + StewardWorkerHeartbeat.Interval(settings.WorkerHeartbeatMinutes,
                    settings.WorkerHeartbeatMaxMinutes, parent.SubAgentRunner.UnproductiveStreak(steward.StewardID, agent.AgentID));
            return new StoryAgent(agent.AgentID, name, "sleeping", next < now ? now : next);
        }).ToList();
    }

    // ── parts, pure where they can be ──

    private static GrandPlanVersion? CurrentPlan(GrandPlanDocument doc) =>
        doc.Versions.Where(v => v.Status == GrandPlanVersionStatus.Approved).MaxBy(v => v.Version);

    private static DateTime PlanStart(GrandPlanDocument doc, Steward steward) =>
        doc.Versions.Count == 0 ? steward.CreatedAt : doc.Versions.Min(v => v.SubmittedAt);

    private static DateTime WrittenAt(GrandPlanVersion? plan, Steward steward) => plan?.SubmittedAt ?? steward.CreatedAt;

    private static bool IsRunning(Steward steward) =>
        steward.Status is StewardStatus.Active or StewardStatus.Planning && !steward.HaltedFromStatus.HasValue;

    private static string StatusOf(PlanMilestone m) =>
        (m.Status == MilestoneStatus.Blocked ? MilestoneStatus.InProgress : m.Status).ToString();

    public static (string Text, string Source, DateTime? At) Standing(StewardStoryRecord record, GrandPlanVersion? plan, Steward steward)
    {
        if (!string.IsNullOrWhiteSpace(record.Summary)) return (record.Summary, "commander", record.SummaryAt);
        if (!string.IsNullOrWhiteSpace(plan?.Summary)) return (FirstSentences(plan.Summary, 240), "plan", plan.SubmittedAt);
        return (FirstSentences(steward.Goal ?? "", 240), "goal", steward.CreatedAt);
    }

    public static (List<StewardStrategyMove> Moves, string Source, DateTime? At) Strategy(StewardStoryRecord record, GrandPlanVersion? plan)
    {
        if (record.Strategy.Count > 0) return (record.Strategy, "commander", record.StrategyAt);
        var tracks = (plan?.Content?.Workstreams ?? new()).Where(w => !string.IsNullOrWhiteSpace(w.Name))
            .Take(StewardStoryStore.MaxStrategyMoves)
            .Select(w => new StewardStrategyMove { Title = w.Name, Why = FirstSentences(w.Description ?? "", 200) }).ToList();
        return (tracks, tracks.Count > 0 ? "plan" : "", tracks.Count > 0 ? plan!.SubmittedAt : null);
    }

    public static List<StoryMilestone> BuildMilestones(GrandPlanVersion? plan, DateTime planStart, DateTime now, bool running,
        IReadOnlyDictionary<string, string> names, Func<string, bool> hasPicture)
    {
        var milestones = plan?.Content?.Milestones ?? new();
        if (milestones.Count == 0) return new();
        var timing = StewardStoryTimeline.Estimate(milestones, planStart, plan!.SubmittedAt, now, running);
        var titles = milestones.ToDictionary(m => m.ID, m => m.Title, StringComparer.OrdinalIgnoreCase);
        return StewardStoryTimeline.InRoadOrder(milestones).Select(m =>
        {
            var at = timing[m.ID];
            return new StoryMilestone
            {
                MilestoneID = m.ID, Title = m.Title, Detail = m.Detail, Status = StatusOf(m),
                OwnerAgentID = m.OwnerAgentID,
                Owner = m.OwnerAgentID != null && names.TryGetValue(m.OwnerAgentID, out var owner) ? owner : null,
                After = m.DependsOn.Where(titles.ContainsKey).Select(dep => titles[dep]).ToList(),
                Obstacle = m.BlockReason,
                ReachedAt = at.ReachedAt, ExpectedAt = at.ExpectedAt, ExpectedBasis = at.Basis, Overdue = at.Overdue,
                Target = m.Status == MilestoneStatus.Done ? null : m.Target,
                ArtifactID = Picture(m, hasPicture),
            };
        }).ToList();
    }

    private static string? Picture(PlanMilestone m, Func<string, bool> hasPicture) =>
        m.Evidence.AsEnumerable().Reverse().SelectMany(e => e.ArtifactIDs ?? new()).FirstOrDefault(hasPicture);

    public static StoryProgress? BuildProgress(Steward steward, StewardStoryRecord record, IEnumerable<StewardObservable> observables, DateTime now)
    {
        var choice = steward.PinnedResult ?? steward.CommanderResult;
        // A target belongs to the measure it was set for; after a switch it would describe the wrong thing.
        if (choice == null || record.ResultTarget is not { } target || record.ResultTargetObservableID != choice.ObservableID) return null;
        var o = observables.FirstOrDefault(x => x.ObservableID == choice.ObservableID);
        if (o?.NumericValue is not { } value) return null;
        return new StoryProgress
        {
            Name = o.Name, Value = value, Target = target, Format = o.Format.ToString(), Unit = o.Unit, ObservedAt = o.ObservedAt,
            Stale = o.StaleAfter.HasValue && now - o.ObservedAt > o.StaleAfter,
            Percent = choice.Direction == "lower" || target <= 0 ? null : Math.Round(Math.Clamp(value / target * 100, 0, 100), 1),
        };
    }

    private StoryNow BuildNow(string stewardID, IReadOnlyDictionary<string, string> names)
    {
        var steps = parent.RuntimeState.ListSteps(stewardID);
        var active = parent.RuntimeState.GetActiveStep(stewardID);
        var now = new StoryNow();
        if (active != null)
        {
            now.Text = active.Title;
            now.Since = active.StartedAt ?? active.CreatedAt;
            now.By = active.OwnerAgentID != null && names.TryGetValue(active.OwnerAgentID, out var owner) ? owner : null;
        }
        else
        {
            var digest = parent.Digests.GetDigest(stewardID);
            now.Text = FirstSentences(digest.CurrentFocus ?? "", 220);
            if (now.Text.Length > 0) now.Since = digest.UpdatedAt;
        }
        now.Next = steps.Where(s => s.IsOpen && s.StepID != active?.StepID).OrderBy(s => s.Order).Select(s => s.Title).Take(5).ToList();
        var picture = parent.Artifacts.LatestScreenshot(stewardID);
        now.ArtifactID = picture?.ArtifactID;
        now.PictureAt = picture?.CapturedAt;
        return now;
    }

    private List<StoryMadeItem> Made(string stewardID, IReadOnlyDictionary<string, string> names)
    {
        var now = DateTime.UtcNow;
        if (made.TryGetValue(stewardID, out var cached) && now - cached.At < MadeLifetime) return cached.Items;
        var files = parent.Files.ListImportantFiles(stewardID);
        var items = BuildMade(parent.Stories.Get(stewardID), CurrentPlan(parent.GrandPlans.Get(stewardID)),
            parent.EventLog.ListExternalActions(stewardID), files, names, id => parent.Artifacts.HasBytes(stewardID, id));
        made[stewardID] = new(now, items);
        return items;
    }

    /// <summary>
    /// What is remembered now, refreshed in the background: the first read of a Steward scans its whole
    /// event log, which must not hold up the fleet overview after a restart.
    /// </summary>
    private List<StoryMadeItem> MadeOrQueue(string stewardID, IReadOnlyDictionary<string, string> names)
    {
        bool known = made.TryGetValue(stewardID, out var cached);
        if ((!known || DateTime.UtcNow - cached!.At >= MadeLifetime) && refreshing.TryAdd(stewardID, 0))
            _ = Task.Run(() =>
            {
                try { Made(stewardID, names); }
                catch (Exception ex) { try { _ = parent.ServiceLogError(ex, "Demiurge story: reading results failed"); } catch { } }
                finally { refreshing.TryRemove(stewardID, out _); }
            });
        return known ? cached!.Items : new();
    }

    /// <summary>Drops the remembered results after a change, so what an agent just showed appears at once.</summary>
    public void Forget(string stewardID)
    {
        // Marked stale rather than removed, so the map keeps showing the last result meanwhile.
        if (made.TryGetValue(stewardID, out var cached)) made[stewardID] = cached with { At = DateTime.MinValue };
    }

    /// <summary>Everything a Steward has to show, newest first.</summary>
    public static List<StoryMadeItem> BuildMade(StewardStoryRecord record, GrandPlanVersion? plan,
        IEnumerable<StewardEvent> externalActions, IEnumerable<StewardFileEntry> importantFiles,
        IReadOnlyDictionary<string, string> names, Func<string, bool> hasPicture)
    {
        string? Name(string? agentID) => agentID != null && names.TryGetValue(agentID, out var name) ? name : null;
        string? Kept(string? artifactID) => artifactID != null && hasPicture(artifactID) ? artifactID : null;
        var items = new List<StoryMadeItem>();

        foreach (var m in (plan?.Content?.Milestones ?? new()).Where(m => m.Status == MilestoneStatus.Done))
            if (StewardStoryTimeline.ReachedAt(m) is { } reached)
                items.Add(new()
                {
                    Kind = "milestone", Title = m.Title, At = reached, By = Name(m.OwnerAgentID), ArtifactID = Picture(m, hasPicture),
                    Detail = FirstSentences(m.Evidence.LastOrDefault()?.Summary ?? m.Detail ?? "", 200),
                });

        foreach (var h in record.Highlights)
            items.Add(new() { Kind = "highlight", Title = h.Title, Detail = h.Detail, At = h.At, By = Name(h.AgentID), ArtifactID = Kept(h.ArtifactID), FilePath = h.FilePath });

        var shown = record.Highlights.Select(h => h.FilePath).Where(p => p != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var f in importantFiles.Where(f => !shown.Contains(f.Path)))
        {
            string file = f.Path[(f.Path.LastIndexOf('/') + 1)..];
            items.Add(new()
            {
                Kind = "file", Title = string.IsNullOrWhiteSpace(f.Description) ? file : FirstSentences(f.Description, 80),
                Detail = string.IsNullOrWhiteSpace(f.Description) ? "" : file, At = f.CreatedUtc, FilePath = f.Path, MimeType = f.MimeType,
                By = Name(f.CreatedBy?.ID),
            });
        }

        // One of a kind reads as an achievement; twenty of a kind read as one number.
        foreach (var kind in externalActions.Select(e => (Event: e, Action: ParseAction(e.Text))).GroupBy(x => x.Action.Kind))
        {
            var newestFirst = kind.OrderByDescending(x => x.Event.Sequence).ToList();
            string? PictureOf(StewardEvent e) => Kept(record.ActionPictures.GetValueOrDefault(e.Sequence));
            if (newestFirst.Count > 3 && kind.Key != "other")
                items.Add(new()
                {
                    Kind = "action", Count = newestFirst.Count, At = newestFirst[0].Event.Timestamp,
                    Title = $"{newestFirst.Count.ToString("N0", CultureInfo.InvariantCulture)} {Plural(kind.Key)}",
                    Detail = "Latest: " + ActionTitle(newestFirst[0].Action),
                    ArtifactID = newestFirst.Select(x => PictureOf(x.Event)).FirstOrDefault(p => p != null),
                });
            else
                foreach (var (e, action) in newestFirst.Take(20))
                    items.Add(new() { Kind = "action", Title = ActionTitle(action), Detail = action.Summary, At = e.Timestamp, By = Name(e.AgentID), ArtifactID = PictureOf(e) });
        }
        return items.OrderByDescending(i => i.At).ToList();
    }

    public sealed record ExternalActionText(string Kind, string Target, string Summary);

    /// <summary>Reads back what <see cref="StewardExternalActions.Compose"/> wrote.</summary>
    public static ExternalActionText ParseAction(string? text)
    {
        var m = Regex.Match(text ?? "", @"^(?<kind>[a-z_]+)(?: @ (?<target>.*?))?(?: — (?<summary>.*?))?(?: \[evidence: .*\])?$", RegexOptions.Singleline);
        return m.Success
            ? new(StewardExternalActions.NormalizeKind(m.Groups["kind"].Value), m.Groups["target"].Value.Trim(), m.Groups["summary"].Value.Trim())
            : new("other", "", FirstSentences(text ?? "", 200));
    }

    private static string ActionTitle(ExternalActionText a)
    {
        string at = a.Target;
        if (at.Length == 0 || a.Kind == "other")
            return a.Summary.Length > 0 ? FirstSentences(a.Summary, 80) : at.Length > 0 ? at : Capital(Singular(a.Kind));
        return a.Kind switch
        {
            "account_created" => "Opened an account on " + at,
            "email_sent" => "Emailed " + at,
            "form_submitted" => "Submitted a form on " + at,
            "application_submitted" => "Applied at " + at,
            "content_published" => "Published on " + at,
            "message_posted" => "Posted on " + at,
            "purchase_made" => "Bought from " + at,
            "listing_created" => "Listed on " + at,
            "api_key_obtained" => "Got API access to " + at,
            _ => at,
        };
    }

    private static string Singular(string kind) => kind == "api_key_obtained" ? "API key obtained" : kind.Replace('_', ' ');
    private static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    private static string Plural(string kind) => kind switch
    {
        "account_created" => "accounts opened",
        "email_sent" => "emails sent",
        "form_submitted" => "forms submitted",
        "application_submitted" => "applications sent",
        "content_published" => "pieces published",
        "message_posted" => "messages posted",
        "purchase_made" => "purchases made",
        "listing_created" => "listings created",
        "api_key_obtained" => "API keys obtained",
        _ => "actions",
    };

    private Dictionary<string, string> AgentNames(string stewardID) =>
        parent.SubAgents.ListAll(stewardID).GroupBy(a => a.AgentID, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => NameOf(g.First()), StringComparer.OrdinalIgnoreCase);

    /// <summary>"market-researcher" → "Market researcher"; an agent without a role is "Agent", never its ID.</summary>
    public static string NameOf(StewardAgentRecord agent) =>
        StewardSubAgentManager.IsCommander(agent) ? "Commander"
        : string.IsNullOrWhiteSpace(agent.Role) ? "Agent" : Capital(Regex.Replace(agent.Role.Trim(), @"[-_\s]+", " "));

    /// <summary>Whole sentences up to a length, so a clipped line still reads as one.</summary>
    public static string FirstSentences(string text, int max)
    {
        string flat = Regex.Replace(text, @"\s+", " ").Trim();
        if (flat.Length <= max) return flat;
        int end = -1;
        foreach (Match stop in Regex.Matches(flat[..max], @"[.!?](?=\s)")) end = stop.Index;
        if (end >= 20) return flat[..(end + 1)];
        int space = flat.LastIndexOf(' ', max - 1);
        return flat[..(space > max / 2 ? space : max - 1)].TrimEnd(',', ';', ':', ' ') + "…";
    }

    // ── keeping pictures ──

    /// <summary>
    /// Keeps the screen an agent was looking at when it published something or created a listing. Only
    /// these two kinds: screens around accounts, applications and purchases can show credentials or
    /// personal details, and those still expire.
    /// </summary>
    public void OnEvent(StewardEvent evt)
    {
        if (evt.Type != StewardEventTypes.ExternalAction || ParseAction(evt.Text).Kind is not ("content_published" or "listing_created")) return;
        // The log raises this inside its append lock.
        _ = Task.Run(() =>
        {
            try
            {
                var record = parent.Stories.Get(evt.StewardID);
                var today = parent.EventLog.ListExternalActions(evt.StewardID)
                    .Count(e => e.Timestamp.Date == evt.Timestamp.Date && record.ActionPictures.ContainsKey(e.Sequence));
                if (today >= ActionPicturesPerDay) return;
                var picture = parent.Artifacts.LatestScreenshot(evt.StewardID, evt.AgentID ?? "commander", evt.Timestamp.AddMinutes(-10));
                if (picture == null || !parent.Artifacts.Keep(evt.StewardID, picture.ArtifactID)) return;
                parent.Stories.SetActionPicture(evt.StewardID, evt.Sequence, picture.ArtifactID);
                Forget(evt.StewardID);
            }
            catch (Exception ex) { try { _ = parent.ServiceLogError(ex, "Demiurge story: keeping a picture failed"); } catch { } }
        });
    }

    /// <summary>The story as the Commander sees it in every wake, so it can keep it true.</summary>
    public static string DescribeForPrompt(StewardStoryRecord record, Steward steward)
    {
        const string how = "Keep it true with observable op:story (summary, strategy, resultTarget), and show each real result as you finish it with observable op:showcase.";
        if (record.SummaryAt == null || record.Strategy.Count == 0)
            return $"STORY KLIVES SEES: {(record.SummaryAt == null ? "no summary written yet" : "no strategy written yet")}. "
                + "Write it in this wake: one plain sentence on where things stand, and 2–3 strategy moves with the reason for each. " + how;
        string target = record.ResultTarget is { } t && record.ResultTargetObservableID == (steward.PinnedResult ?? steward.CommanderResult)?.ObservableID
            ? $" Result target: {t.ToString("0.##", CultureInfo.InvariantCulture)}." : " No target set for the primary result.";
        return $"STORY KLIVES SEES (written {Data_Handling.TemporalFormat.StampMinute(record.SummaryAt.Value)}): {record.Summary} Strategy: "
            + string.Join("; ", record.Strategy.Select(m => m.Title)) + "." + target + " " + how;
    }
}
