using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Omnipotent.Services.KliveAgent.V2;

/// <summary>One tool result, kept whole for the rest of the run.</summary>
internal sealed record StoredResult(string Id, string Tool, bool Success, string Text, JToken? Json, long ElapsedMs, DateTime AtUtc)
{
    /// <summary>Items when the result is a list (or an object holding one main list), else null.</summary>
    public int? ItemCount => AgentResultStore.MainArray(Json)?.Count;
}

/// <summary>
/// Every tool result of a v2 run, stored whole, and the view of it the model gets.
///
/// v1 cut every result to 800 tokens and every list to 40 items ("… more items not shown"), so the model
/// read "the list came back truncated after about eight entries" and guessed. Here nothing is cut silently:
/// the model sees a shaped view that always states how much there is (items, characters) and names the
/// handle (r7) that <see cref="Read"/> pages, filters and projects. Big results never sit in the context,
/// which keeps a request inside Haiku 5.5's cheaper price tier.
/// </summary>
internal sealed class AgentResultStore
{
    private readonly ConcurrentDictionary<string, StoredResult> results = new(StringComparer.OrdinalIgnoreCase);
    private int next;

    /// <summary>Characters of a result the model sees inline before it is shaped.</summary>
    public int InlineBudgetChars { get; init; } = 6_000;

    public StoredResult Add(string tool, bool success, string text, long elapsedMs = 0)
    {
        string id = "r" + Interlocked.Increment(ref next);
        var result = new StoredResult(id, tool, success, text ?? string.Empty, TryParseJson(text), elapsedMs, DateTime.UtcNow);
        results[id] = result;
        return result;
    }

    public StoredResult? Get(string id) =>
        results.TryGetValue((id ?? string.Empty).Trim(), out var result) ? result : null;

    public IReadOnlyCollection<StoredResult> All => results.Values.OrderBy(r => r.AtUtc).ToList();

    internal static JToken? TryParseJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string trimmed = text.TrimStart();
        if (trimmed.Length == 0 || (trimmed[0] != '{' && trimmed[0] != '[')) return null;
        try { return JToken.Parse(text); }
        catch (JsonException) { return null; }
    }

    /// <summary>The list a result is "about": the result itself when it is an array, else the largest array
    /// directly inside an object ({"items": [...], "total": 314} → items).</summary>
    internal static JArray? MainArray(JToken? json) => json switch
    {
        JArray array => array,
        JObject obj => obj.Properties().Select(p => p.Value).OfType<JArray>().OrderByDescending(a => a.Count).FirstOrDefault(),
        _ => null,
    };

    /// <summary>
    /// What the model reads for a result: a header with the handle, outcome, time and size, then the content.
    /// Small results come whole. A large list shows its first items (scalar fields, long strings clipped) and
    /// how many there are; large text shows its start and how much follows. Either way the header says how to
    /// read the rest.
    /// </summary>
    public string View(StoredResult result)
    {
        var header = new StringBuilder();
        header.Append('[').Append(result.Id).Append(" | ").Append(result.Success ? "ok" : "error");
        if (result.ElapsedMs > 0) header.Append(" | ").Append(FormatMs(result.ElapsedMs));
        if (result.ItemCount is int items) header.Append(" | ").Append(items.ToString("N0")).Append(items == 1 ? " item" : " items");
        else header.Append(" | ").Append(result.Text.Length.ToString("N0")).Append(" chars");
        header.Append(']');

        if (result.Text.Length <= InlineBudgetChars)
            return header + "\n" + result.Text;

        if (result.Json != null)
        {
            string shaped = ShapeJson(result.Json, InlineBudgetChars, out int shown, out int total);
            string more = total > shown
                ? $"\n(showing {shown:N0} of {total:N0} items: read_result id:\"{result.Id}\" page:2 for the next ones, where:\"…\" to filter, select:\"a,b\" for fields)"
                : $"\n(long values are clipped here: read_result id:\"{result.Id}\" select:\"field\" for them in full)";
            return header + "\n" + shaped + more;
        }

        string start = result.Text[..InlineBudgetChars];
        int remaining = result.Text.Length - InlineBudgetChars;
        return header + "\n" + start
               + $"\n…({remaining:N0} more chars: read_result id:\"{result.Id}\" page:2 for the next part, where:\"regex\" for matching lines)";
    }

    private static string FormatMs(long ms) => ms < 1000 ? $"{ms} ms" : $"{ms / 1000.0:0.#} s";

    /// <summary>A JSON value cut to a budget: lists keep their first items (each item's long strings
    /// clipped, nested lists and objects summarised beyond the second level), and the count shown is returned.</summary>
    internal static string ShapeJson(JToken json, int budgetChars, out int shownItems, out int totalItems)
    {
        var array = MainArray(json);
        totalItems = array?.Count ?? 0;
        shownItems = 0;
        if (array == null)
        {
            string whole = Clip(json, 0).ToString(Formatting.None);
            return whole.Length <= budgetChars ? whole : whole[..budgetChars] + "…";
        }

        var kept = new JArray();
        int used = 2;
        foreach (var item in array)
        {
            var clipped = Clip(item, 0);
            int size = clipped.ToString(Formatting.None).Length + 1;
            if (used + size > budgetChars && shownItems >= 1) break;
            kept.Add(clipped);
            used += size;
            shownItems++;
        }

        if (json is JArray) return FormatItems(kept);
        // An object around the list: keep its other scalar fields (totals, cursors) and the shortened list.
        var wrapper = new JObject();
        foreach (var property in ((JObject)json).Properties())
        {
            if (ReferenceEquals(property.Value, array)) wrapper[property.Name] = kept;
            else if (property.Value is JValue) wrapper[property.Name] = property.Value;
            else wrapper[property.Name] = Summary(property.Value);
        }
        return wrapper.ToString(Formatting.None);
    }

    private static string FormatItems(JArray items) =>
        "[\n" + string.Join(",\n", items.Select(i => i.ToString(Formatting.None))) + "\n]";

    private static JToken Clip(JToken token, int depth) => token switch
    {
        JValue { Type: JTokenType.String } value when ((string?)value)?.Length > 300 => new JValue(((string)value!)[..300] + "…"),
        JObject obj when depth >= 2 => Summary(obj),
        JArray arr when depth >= 2 => Summary(arr),
        JObject obj => new JObject(obj.Properties().Select(p => new JProperty(p.Name, Clip(p.Value, depth + 1)))),
        JArray arr when arr.Count > 20 => new JArray(arr.Take(20).Select(t => Clip(t, depth + 1)).Append(new JValue($"…{arr.Count - 20} more"))),
        JArray arr => new JArray(arr.Select(t => Clip(t, depth + 1))),
        _ => token.DeepClone(),
    };

    private static JToken Summary(JToken token) => token switch
    {
        JArray arr => new JValue($"[{arr.Count} items]"),
        JObject obj => new JValue("{" + string.Join(", ", obj.Properties().Take(8).Select(p => p.Name)) + (obj.Count > 8 ? ", …" : "") + "}"),
        _ => token.DeepClone(),
    };

    /// <summary>
    /// read_result: a page of a stored result, optionally filtered and projected.
    /// <list type="bullet">
    /// <item><paramref name="select"/>: comma-separated field names ("id,name,status") for each item, or one JSON path
    /// ("$.deployments[?(@.status=='Running')].id").</item>
    /// <item><paramref name="where"/>: keeps items (or text lines) matching a regex, or "field=value".</item>
    /// <item><paramref name="page"/>/<paramref name="pageSize"/>: 1-based paging over items or lines.</item>
    /// </list>
    /// </summary>
    public string Read(string id, string? select = null, string? where = null, int page = 1, int pageSize = 50)
    {
        var result = Get(id);
        if (result == null)
            return $"No result called \"{id}\". This run has: {string.Join(", ", All.Select(r => r.Id + " (" + r.Tool + ")"))}.";
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 500);

        if (result.Json == null)
        {
            var lines = result.Text.Split('\n');
            IEnumerable<string> picked = lines;
            if (!string.IsNullOrWhiteSpace(where)) picked = lines.Where(l => Matches(l, where));
            var list = picked.ToList();
            var slice = list.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            return $"[{result.Id} | lines {(list.Count == 0 ? 0 : (page - 1) * pageSize + 1)}-{(page - 1) * pageSize + slice.Count} of {list.Count:N0}"
                   + (string.IsNullOrWhiteSpace(where) ? "" : $" matching \"{where}\"") + "]\n" + string.Join("\n", slice);
        }

        if (!string.IsNullOrWhiteSpace(select) && select.TrimStart().StartsWith('$'))
        {
            List<JToken> tokens;
            try { tokens = result.Json.SelectTokens(select.Trim()).ToList(); }
            catch (JsonException ex) { return $"That JSON path doesn't parse: {ex.Message}"; }
            var slice = tokens.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            return $"[{result.Id} | {select} | {slice.Count} of {tokens.Count:N0} values, page {page}]\n" + FormatItems(new JArray(slice));
        }

        var array = MainArray(result.Json);
        if (array == null)
        {
            var obj = result.Json;
            if (!string.IsNullOrWhiteSpace(select) && obj is JObject o)
                obj = Project(o, select);
            string text = obj.ToString(Formatting.Indented);
            var lines = text.Split('\n');
            var slice = lines.Skip((page - 1) * pageSize * 4).Take(pageSize * 4);
            return $"[{result.Id} | object, page {page}]\n" + string.Join("\n", slice);
        }

        IEnumerable<JToken> items = array;
        if (!string.IsNullOrWhiteSpace(where)) items = items.Where(item => MatchesItem(item, where));
        var matched = items.ToList();
        var pageItems = matched.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(item => !string.IsNullOrWhiteSpace(select) && item is JObject itemObj ? Project(itemObj, select) : item)
            .ToList();
        int from = matched.Count == 0 ? 0 : (page - 1) * pageSize + 1;
        return $"[{result.Id} | items {from}-{(page - 1) * pageSize + pageItems.Count} of {matched.Count:N0}"
               + (string.IsNullOrWhiteSpace(where) ? "" : $" matching \"{where}\" (of {array.Count:N0})") + "]\n" + FormatItems(new JArray(pageItems));
    }

    private static JObject Project(JObject item, string select)
    {
        var fields = select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var projected = new JObject();
        foreach (string field in fields)
        {
            var value = item.SelectToken(field) ?? item.Properties().FirstOrDefault(p => p.Name.Equals(field, StringComparison.OrdinalIgnoreCase))?.Value;
            projected[field] = value?.DeepClone() ?? JValue.CreateNull();
        }
        return projected;
    }

    private static bool MatchesItem(JToken item, string where)
    {
        var equality = Regex.Match(where, @"^\s*(?<field>[\w.\[\]]+)\s*(?<op>==|=|!=)\s*(?<value>.*?)\s*$");
        if (equality.Success && item is JObject obj)
        {
            var value = obj.SelectToken(equality.Groups["field"].Value)
                        ?? obj.Properties().FirstOrDefault(p => p.Name.Equals(equality.Groups["field"].Value, StringComparison.OrdinalIgnoreCase))?.Value;
            string actual = value?.Type == JTokenType.String ? (string?)value ?? "" : value?.ToString(Formatting.None) ?? "";
            string wanted = equality.Groups["value"].Value.Trim('"', '\'');
            bool equal = string.Equals(actual, wanted, StringComparison.OrdinalIgnoreCase);
            return equality.Groups["op"].Value == "!=" ? !equal : equal;
        }
        return Matches(item.ToString(Formatting.None), where);
    }

    private static bool Matches(string text, string pattern)
    {
        try { return Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)); }
        catch (ArgumentException) { return text.Contains(pattern, StringComparison.OrdinalIgnoreCase); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}
