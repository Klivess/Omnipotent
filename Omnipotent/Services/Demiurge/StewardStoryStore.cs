using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.KliveAPI.Caching;

namespace Omnipotent.Services.Demiurge;

/// <summary>One bet in a Steward's strategy, in words Klives reads.</summary>
public sealed class StewardStrategyMove
{
    public string Title { get; set; } = "";
    public string Why { get; set; } = "";
}

/// <summary>A result worth showing Klives, with its picture when there is one.</summary>
public sealed class StewardHighlight
{
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTime At { get; set; } = DateTime.UtcNow;
    public string AgentID { get; set; } = "";
    public string? ArtifactID { get; set; }
    public string? FilePath { get; set; }
}

/// <summary>What a Steward says about itself: where it stands, its strategy, and what it has to show.</summary>
public sealed class StewardStoryRecord
{
    public string StewardID { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTime? SummaryAt { get; set; }
    public List<StewardStrategyMove> Strategy { get; set; } = new();
    public DateTime? StrategyAt { get; set; }
    /// <summary>The value the primary result has to reach, and the observable it was set for.</summary>
    public double? ResultTarget { get; set; }
    public string? ResultTargetObservableID { get; set; }
    public List<StewardHighlight> Highlights { get; set; } = new();
    /// <summary>External-action event sequence → the screenshot kept for it.</summary>
    public Dictionary<long, string> ActionPictures { get; set; } = new();
}

/// <summary>
/// The Commander-written part of a Steward's story. One file per Steward, per-Steward lock, atomic
/// writes; records are held in memory because the fleet overview reads them every few seconds.
///
/// Layout: Demiurge/Stories/&lt;stewardID&gt;.story.json
/// </summary>
public sealed class StewardStoryStore
{
    public const int MaxHighlights = 400;
    public const int MaxStrategyMoves = 4;
    public const int MaxSummaryLength = 280;
    public const int MaxTitleLength = 80;
    public const int MaxDetailLength = 240;

    // Klives reads names, never IDs: long hex strings, agent IDs, and plan refs such as m3 or c1.
    private static readonly Regex MachineReference = new(
        @"\b(?:(?i:[0-9a-f]{12,}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f-]{12,}|(?:sub|agent|step)-[0-9a-f]{4,})|[mcrpw]\d{1,2})\b",
        RegexOptions.Compiled);

    private readonly string dir;
    private readonly Action<string> log;
    private readonly ConcurrentDictionary<string, object> locks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StewardStoryRecord> loaded = new(StringComparer.Ordinal);

    public StewardStoryStore(Action<string>? log = null, string? directory = null)
    {
        this.log = log ?? (_ => { });
        dir = directory ?? OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeStoriesDirectory);
        Directory.CreateDirectory(dir);
    }

    private object LockFor(string stewardID) => locks.GetOrAdd(stewardID, _ => new object());
    private string PathFor(string stewardID) => Path.Combine(dir, stewardID + ".story.json");
    private static string CacheKey(string stewardID) => "demiurge:story:" + stewardID;

    public StewardStoryRecord Get(string stewardID)
    {
        CacheDeps.NoteRead(CacheKey(stewardID));
        lock (LockFor(stewardID)) return Clone(LoadLocked(stewardID));
    }

    public StewardStoryRecord SetStanding(string stewardID, string? summary,
        IReadOnlyList<StewardStrategyMove>? strategy, double? resultTarget, string? resultObservableID)
    {
        summary = summary?.Trim();
        if (string.IsNullOrEmpty(summary) && strategy == null && resultTarget == null)
            throw new ArgumentException("Provide summary, strategy, or resultTarget.");
        if (!string.IsNullOrEmpty(summary)) RequireReadable("summary", summary, MaxSummaryLength);
        if (strategy != null)
        {
            if (strategy.Count is 0 or > MaxStrategyMoves)
                throw new ArgumentException($"Give 1–{MaxStrategyMoves} strategy moves.");
            foreach (var move in strategy)
            {
                RequireReadable("strategy title", move.Title, MaxTitleLength);
                RequireReadable("strategy why", move.Why, MaxDetailLength);
            }
        }
        if (resultTarget is { } target)
        {
            if (!double.IsFinite(target)) throw new ArgumentException("resultTarget must be a finite number.");
            if (string.IsNullOrWhiteSpace(resultObservableID))
                throw new ArgumentException("resultTarget needs a primary result: choose one first with observable op:select_result.");
        }
        return Update(stewardID, record =>
        {
            var now = DateTime.UtcNow;
            if (!string.IsNullOrEmpty(summary)) { record.Summary = summary; record.SummaryAt = now; }
            if (strategy != null)
            {
                record.Strategy = strategy.Select(m => new StewardStrategyMove { Title = m.Title.Trim(), Why = m.Why.Trim() }).ToList();
                record.StrategyAt = now;
            }
            if (resultTarget != null) { record.ResultTarget = resultTarget; record.ResultTargetObservableID = resultObservableID; }
        });
    }

    /// <summary>Adds a highlight, or refreshes the one with the same title.</summary>
    public StewardStoryRecord AddHighlight(string stewardID, StewardHighlight highlight)
    {
        CheckHighlight(highlight.Title, highlight.Detail);
        return Update(stewardID, record =>
        {
            var existing = record.Highlights.FirstOrDefault(h => string.Equals(h.Title, highlight.Title.Trim(), StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                highlight.ArtifactID ??= existing.ArtifactID;
                highlight.FilePath ??= existing.FilePath;
                record.Highlights.Remove(existing);
            }
            highlight.Title = highlight.Title.Trim();
            highlight.Detail = highlight.Detail.Trim();
            record.Highlights.Add(highlight);
            if (record.Highlights.Count > MaxHighlights)
                record.Highlights.RemoveRange(0, record.Highlights.Count - MaxHighlights);
        });
    }

    public static void CheckHighlight(string? title, string? detail)
    {
        RequireReadable("title", title, MaxTitleLength);
        if (!string.IsNullOrWhiteSpace(detail)) RequireReadable("detail", detail, MaxDetailLength);
    }

    public void SetActionPicture(string stewardID, long eventSequence, string artifactID) =>
        Update(stewardID, record => record.ActionPictures[eventSequence] = artifactID);

    private static void RequireReadable(string what, string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException($"Provide {what}.");
        if (text.Trim().Length > max) throw new ArgumentException($"Keep {what} within {max} characters; Klives reads it at a glance.");
        var match = MachineReference.Match(text);
        if (match.Success)
            throw new ArgumentException($"'{match.Value}' in {what} is an internal reference. Use the plain name of the thing.");
    }

    private StewardStoryRecord Update(string stewardID, Action<StewardStoryRecord> mutate)
    {
        lock (LockFor(stewardID))
        {
            var next = Clone(LoadLocked(stewardID, forWrite: true));
            mutate(next);
            next.StewardID = stewardID;
            string path = PathFor(stewardID);
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, JsonConvert.SerializeObject(next, Formatting.Indented));
                File.Move(tmp, path, overwrite: true);
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
            loaded[stewardID] = next;
            CacheDeps.Bump(CacheKey(stewardID));
            return Clone(next);
        }
    }

    private StewardStoryRecord LoadLocked(string stewardID, bool forWrite = false)
    {
        if (loaded.TryGetValue(stewardID, out var cached)) return cached;
        string path = PathFor(stewardID);
        var record = new StewardStoryRecord { StewardID = stewardID };
        if (File.Exists(path))
        {
            string text;
            try { text = File.ReadAllText(path); }
            catch (Exception ex) when (!forWrite)
            {
                // Not remembered: the next read tries again. A write must not start over on top of it.
                log($"Story for {stewardID} could not be read: {ex.Message}");
                return record;
            }
            try { record = JsonConvert.DeserializeObject<StewardStoryRecord>(text) ?? record; }
            catch (JsonException ex)
            {
                string aside = path + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                File.Copy(path, aside, overwrite: true);
                log($"Story for {stewardID} does not parse ({ex.Message}); kept a copy as {Path.GetFileName(aside)}.");
            }
        }
        record.Strategy ??= new();
        record.Highlights ??= new();
        record.ActionPictures ??= new();
        return loaded[stewardID] = record;
    }

    private static StewardStoryRecord Clone(StewardStoryRecord record) =>
        JsonConvert.DeserializeObject<StewardStoryRecord>(JsonConvert.SerializeObject(record))!;
}
