using System.Text;
using System.Text.Json;
using Omnipotent.Services.ComputerControl;

namespace Omnipotent.Services.Demiurge.Containers
{
    /// <summary>
    /// The browser helper's answers in the words an agent acts on: which fields of a form hold what was
    /// asked for, where a download went, and what a failed call found instead of its control. The raw JSON
    /// spends most of its length on geometry and 200-character refs.
    /// </summary>
    internal static class BrowserActionText
    {
        /// <summary>
        /// What the helper knows besides the message of an error: the options a list offers, the nearest
        /// controls, what covers the control, and which page this was. "" when it said nothing more.
        /// </summary>
        public static string ErrorContext(JsonElement root, string desktop)
        {
            var text = new StringBuilder();
            if (Object(root, "error") is { } error)
            {
                var detail = Object(error, "detail");
                AppendList(text, "Options: ", Strings(detail, "options").Concat(Strings(error, "options")), 30);
                AppendList(text, "Closest controls: ", Items(error, "nearby").Concat(Items(error, "candidates")).Take(8).Select(c => Control(c, desktop)), 8);
                if (Object(error, "geometry") is { } geometry && Object(geometry, "interceptedBy") is { } cover)
                    text.Append(" Covered by: ").Append(Control(cover, desktop)).Append('.');
            }
            text.Append(Page(root));
            return text.ToString();
        }

        /// <summary>" Page: "Title" (address). What is wrong with it", or "" when the answer names no page.</summary>
        public static string Page(JsonElement root)
        {
            string title = Str(root, "title"), url = Str(root, "url"), condition = Str(root, "pageCondition");
            var text = new StringBuilder();
            if (url.Length > 0 || title.Length > 0)
                text.Append($" Page: \"{(title.Length > 0 ? Clip(title, 120) : "(untitled)")}\"{(url.Length > 0 ? $" ({Clip(url, 220)})" : "")}.");
            // Some errors are the page's state themselves.
            if (condition.Length > 0 && !(Object(root, "error") is { } error && Str(error, "message").Contains(condition, StringComparison.Ordinal))) text.Append(' ').Append(Clip(condition, 400));
            return text.ToString();
        }

        /// <summary>
        /// One line per field of an op=fill_form answer, numbered as they were given. Private fields come
        /// without their content, and a field that holds exactly what was asked for is not repeated back.
        /// </summary>
        public static string Form(JsonElement root)
        {
            var text = new StringBuilder();
            foreach (var field in Items(root, "fields"))
            {
                bool ok = True(field, "ok");
                string asked = Str(field, "asked"), actual = Str(field, "actual"), error = Str(field, "error");
                text.Append($"\n[{Number(field, "index") + 1}] {Clip(Str(field, "field"), 90)}: ").Append(ok ? "ok" : "NOT DONE");
                if (True(field, "secret")) text.Append(" (private, content not shown)");
                else if (!ok && asked.Length > 0) text.Append($", asked for \"{Clip(asked, 160)}\"");
                if (actual.Length > 0 && !(ok && string.Equals(actual.Trim(), asked.Trim(), StringComparison.Ordinal)))
                    text.Append($", holds \"{Clip(actual, 160)}\"");
                if (Str(field, "note") is { Length: > 0 } note) text.Append(". ").Append(Clip(note, 200));
                if (error.Length > 0) text.Append(". ").Append(Clip(error, 400));
                AppendList(text, "Options: ", Strings(field, "options"), 30);
                AppendList(text, "Fields on the page: ", Strings(field, "closest"), 15);
                if (Str(field, "pageSays") is { Length: > 0 } says) text.Append($" The page says: \"{Clip(says, 200)}\"");
            }
            var left = Strings(root, "stillRequired").ToList();
            if (left.Count > 0) text.Append("\nRequired and still empty: ").Append(string.Join(", ", left.Select(l => Clip(l, 80))));
            string page = Page(root);
            if (page.Length > 0) text.Append('\n').Append(page.TrimStart());
            return text.ToString();
        }

        /// <summary>A form's outcome for the history, which keeps no values: only the names of the fields that are not done.</summary>
        public static string FormForHistory(JsonElement root)
        {
            var undone = Items(root, "fields").Where(f => !True(f, "ok")).Select(f => Clip(Str(f, "field"), 60)).ToList();
            int total = Items(root, "fields").Count();
            return $"browser op=fill_form: {total - undone.Count} of {total} fields hold what was asked for."
                + (undone.Count == 0 ? "" : " Not done: " + string.Join(", ", undone) + ".")
                + " What was typed was left out of the history.";
        }

        /// <summary>Where each file of an op=download answer is, or how far it has come.</summary>
        public static string Downloads(JsonElement root)
        {
            var text = new StringBuilder();
            int number = 0;
            bool running = false, tabKept = false;
            foreach (var file in Items(root, "downloads"))
            {
                string state = Str(file, "state"), title = Clip(Str(file, "name"), 160), note = Str(file, "note");
                text.Append($"\n[{++number}] ");
                if (state == "completed") text.Append($"Saved {Str(file, "path")} ({Size(Number(file, "bytes"))}, {Str(file, "type")})");
                else if (state == "running")
                {
                    running = true;
                    tabKept |= file.TryGetProperty("tabKept", out var kept) && kept.ValueKind == JsonValueKind.True;
                    long total = Number(file, "totalBytes");
                    text.Append($"Still downloading {title} into {Str(file, "folder")}: {Size(Number(file, "bytes"))}{(total > 0 ? " of " + Size(total) : "")} so far");
                }
                else text.Append($"Failed: {title}");
                text.Append('.');
                if (note.Length > 0) text.Append(' ').Append(Clip(note, 300));
            }
            if (running) text.Append($"\nIt goes on by itself{(tabKept ? ", and the tab it came from is kept open" : "")}. Use op=download with no target to wait for it again.");
            // Said the way a click says it, which is where the purchase guard reads what was pressed.
            if (Object(root, "control") is { } pressed && Str(pressed, "name") is { Length: > 0 } name)
                text.Append($"\nIt landed on {(Str(pressed, "role") is { Length: > 0 } role ? role : "control")} '{Clip(name.Replace('\'', '’'), 100)}'.");
            string page = Page(root);
            if (page.Length > 0) text.Append('\n').Append(page.TrimStart());
            return text.ToString();
        }

        /// <summary>The tabs a navigation closed, and the ones it left open because they hold something.</summary>
        public static string Tabs(JsonElement root)
        {
            var text = new StringBuilder();
            AppendList(text, "Closed: ", Items(root, "closedTabs").Select(Tab), 6);
            AppendList(text, "Not closed, because they hold something: ", Items(root, "keptTabs").Select(tab => $"{Tab(tab)}, {Clip(Str(tab, "reason"), 160)}"), 6);
            return text.ToString();
        }

        private static string Tab(JsonElement tab) =>
            $"\"{(Str(tab, "title") is { Length: > 0 } title ? Clip(title, 70) : "(untitled)")}\" ({Clip(Str(tab, "url"), 120)})";

        private static string Control(JsonElement control, string desktop)
        {
            string reference = Str(control, "ref"), kind = Str(control, "role");
            if (kind.Length == 0) kind = Str(control, "tag");
            string name = new[] { "name", "label", "text", "placeholder", "htmlName", "id" }.Select(key => Str(control, key)).FirstOrDefault(value => value.Length > 0) ?? "";
            return ((reference.Length > 0 ? BrowserRefAliases.Shorten(desktop, reference) + " " : "") + kind + (name.Length > 0 ? $" \"{Clip(name, 70)}\"" : "")
                + (True(control, "disabled") ? " (disabled)" : "")).Trim();
        }

        private static void AppendList(StringBuilder text, string heading, IEnumerable<string> items, int most)
        {
            var all = items.Where(item => item.Length > 0).ToList();
            if (all.Count == 0) return;
            text.Append(' ').Append(heading).Append(string.Join("; ", all.Take(most).Select(item => Clip(item, 360))))
                .Append(all.Count > most ? $" and {all.Count - most} more." : ".");
        }

        private static string Size(long bytes) => FormattableString.Invariant(bytes < 10_000 ? $"{bytes} bytes"
            : bytes < 1_000_000 ? $"{bytes / 1000d:0.#} KB" : bytes < 1_000_000_000 ? $"{bytes / 1_000_000d:0.#} MB" : (FormattableString)$"{bytes / 1_000_000_000d:0.##} GB");

        private static JsonElement? Object(JsonElement? holder, string name) =>
            holder is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.Object ? found : null;

        private static IEnumerable<JsonElement> Items(JsonElement? holder, string name) =>
            holder is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.Array
                ? found.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object) : Enumerable.Empty<JsonElement>();

        private static IEnumerable<string> Strings(JsonElement? holder, string name) =>
            holder is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var found) && found.ValueKind == JsonValueKind.Array
                ? found.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => (item.GetString() ?? "").Trim()) : Enumerable.Empty<string>();

        private static string Str(JsonElement holder, string name) =>
            holder.ValueKind == JsonValueKind.Object && holder.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? (value.GetString() ?? "").Trim() : "";

        private static bool True(JsonElement holder, string name) =>
            holder.ValueKind == JsonValueKind.Object && holder.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        private static long Number(JsonElement holder, string name) =>
            holder.ValueKind == JsonValueKind.Object && holder.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out long number) ? number : 0;

        private static string Clip(string text, int max) => ComputerAudit.Truncate(string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), max);
    }
}
