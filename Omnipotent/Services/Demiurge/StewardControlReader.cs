using System.Text.Json;
using Newtonsoft.Json.Linq;
using static Omnipotent.Services.Demiurge.StewardSensitiveInputPolicy;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Reads a page, and what one control on it is called, before an agent's input reaches it. Only the
    /// helper's evaluate is used: its op=locate brings the tab to the front, which re-orders the tab list
    /// and would send the agent's own tabIndex to another page.
    /// </summary>
    internal sealed class StewardControlReader
    {
        private const int MaxFrames = 12;

        /// <summary>Runs one mode=cdp request of the browser helper; null when it cannot answer.</summary>
        private readonly Func<object, Task<string?>> cdp;
        public StewardControlReader(Func<object, Task<string?>> cdp) => this.cdp = cdp;

        public async Task<StewardPurchaseReader.PageView?> ReadPageAsync(BrowserTab tab) =>
            StewardPurchaseReader.ParsePage(await EvaluateAsync(tab.ID, "", StewardPurchaseReader.PageScript), tab.Url);

        /// <summary>
        /// The label of the control this call picks by ref or locator, resolved the way the helper will:
        /// the most purchase-like of its name, its text and the button around it (or, for a key pressed in
        /// a field, the button that submits its form). "" when it has none, null when it is not found.
        /// </summary>
        public async Task<string?> ReadLabelAsync(BrowserTab tab, string toolName, JObject args)
        {
            bool press = toolName == "computer_browser_action" && string.Equals(((string?)args["op"])?.Trim(), "press", StringComparison.OrdinalIgnoreCase);
            if ((string?)args["ref"] is { Length: > 0 } reference)
            {
                if (ReadRef(reference) is not { } place || place.Tab != tab.ID) return null;
                bool ownTarget = place.Endpoint.Length > 0 && place.Endpoint != tab.ID;
                var found = Parse(await EvaluateAsync(ownTarget ? place.Endpoint : tab.ID, ownTarget ? "" : place.Frame,
                    Script(new { path = place.Path, press })));
                return Best(found?.Labels);
            }

            string Text(string field) => ((string?)args[field] ?? "").Trim();
            int skip = args["occurrence"]?.Type == JTokenType.Integer ? (int)Math.Clamp((long)args["occurrence"]!, 0, 1000) : 0;
            string css = Text("css");
            string Query() => Script(new
            {
                name = Text("name"), text = toolName == "computer_cdp" ? "" : Text("text"), role = Text("role"), tag = Text("tag"),
                css = css.Length > 0 ? css : Text("selector"), label = Text("label"), placeholder = Text("placeholder"), testId = Text("testId"),
                exact = args["exact"]?.Type == JTokenType.Boolean && (bool)args["exact"]!, skip, press,
            });

            // Frames are searched in the helper's order, so an occurrence number means the same control.
            var top = Parse(await EvaluateAsync(tab.ID, "", Query()));
            if (top == null) return null;
            if (top.Labels != null) return Best(top.Labels);
            if (!top.HasFrames) return null;
            skip -= top.Total;
            foreach (string frame in ChildFrames(await cdp(new { action = "send", target = tab.ID, method = "Page.getFrameTree", timeoutMs = 4000 })).Take(MaxFrames))
            {
                var inner = Parse(await EvaluateAsync(tab.ID, frame, Query()));
                if (inner?.Labels != null) return Best(inner.Labels);
                skip -= inner?.Total ?? 0;
            }
            return null;
        }

        private Task<string?> EvaluateAsync(string target, string frameId, string expression) => cdp(new
        {
            action = "evaluate", target, frameId, world = "isolated", timeoutMs = 4000, expression,
        });

        private static string? Best(List<string>? labels) => labels == null ? null
            : labels.Where(l => l.Length > 0).OrderByDescending(l => LabelKind(l))
                .ThenByDescending(l => StewardPurchaseReader.ParseMoney(l) != null).FirstOrDefault() ?? "";

        private static string Script(object query) => ControlScript + "(" + JsonSerializer.Serialize(query) + ")";

        private sealed record Found(int Total, List<string>? Labels, bool HasFrames);

        private static Found? Parse(string? helperJson)
        {
            if (string.IsNullOrWhiteSpace(helperJson)) return null;
            try
            {
                using var document = JsonDocument.Parse(helperJson);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Object
                    || !value.TryGetProperty("total", out var total) || !total.TryGetInt32(out int count)) return null;
                return new Found(count,
                    value.TryGetProperty("labels", out var labels) && labels.ValueKind == JsonValueKind.Array
                        ? labels.EnumerateArray().Select(l => l.ValueKind == JsonValueKind.String ? l.GetString()! : "").ToList() : null,
                    value.TryGetProperty("frames", out var frames) && frames.ValueKind == JsonValueKind.True);
            }
            catch (JsonException) { return null; }
        }

        private static (string Tab, string Frame, string Endpoint, int[] Path)? ReadRef(string reference)
        {
            if (DecodeRef(reference) is not { } body || body["path"] is not JArray { Count: > 0 and <= 160 } path
                || path.Any(part => part.Type != JTokenType.Integer || !int.TryParse(part.ToString(), out _))) return null;
            return ((string?)body["tab"] ?? "", (string?)body["frame"] ?? "", (string?)body["endpoint"] ?? "", path.Select(part => (int)part).ToArray());
        }

        /// <summary>The frames below the page itself, depth first, from a Page.getFrameTree answer.</summary>
        private static List<string> ChildFrames(string? helperJson)
        {
            var frames = new List<string>();
            JToken? tree;
            try { tree = JObject.Parse(helperJson ?? "{}").SelectToken("result.frameTree"); }
            catch (Newtonsoft.Json.JsonException) { return frames; }
            void Walk(JToken? node)
            {
                foreach (var child in node?["childFrames"] as JArray ?? new JArray())
                {
                    if ((string?)child.SelectToken("frame.id") is { Length: > 0 } id) frames.Add(id);
                    Walk(child);
                }
            }
            Walk(tree);
            return frames;
        }

        /// <summary>Finds the control exactly as browser-inspect.py's CONTROL_LIBRARY does (its __match,
        /// __collect and __resolvePath) and returns labels only, never a field's value.</summary>
        internal const string ControlScript = """
            (q => {
              const clean = s => String(s == null ? '' : s).replace(/\s+/g, ' ').trim();
              const norm = s => clean(s).toLowerCase();
              const clip = (s, n) => { s = clean(s); return s.length <= n ? s : s.slice(0, n) + '…'; };
              const tagOf = e => e.tagName.toLowerCase();
              const typeOf = e => (e.getAttribute('type') || '').toLowerCase();
              const rootOf = e => e.getRootNode ? e.getRootNode() : document;
              const said = e => e.innerText || e.textContent || '';
              const labelOf = e => {
                try {
                  const direct = e.labels ? Array.from(e.labels).map(said).join(' ') : '';
                  if (direct.trim()) return clip(direct, 240);
                  const parent = e.closest('label');
                  if (parent) return clip(said(parent), 240);
                  const id = e.getAttribute('id'), root = rootOf(e);
                  const found = id && root.querySelector ? root.querySelector('label[for="' + CSS.escape(id) + '"]') : null;
                  if (found) return clip(said(found), 240);
                } catch (_) {}
                return '';
              };
              const roleOf = e => {
                const explicit = (e.getAttribute('role') || '').trim().split(/\s+/)[0];
                if (explicit) return explicit.toLowerCase();
                const tag = tagOf(e), type = typeOf(e);
                if (tag === 'button' || tag === 'summary' || (tag === 'input' && ['button', 'submit', 'reset', 'image'].includes(type))) return 'button';
                if (tag === 'a' && e.hasAttribute('href')) return 'link';
                if (tag === 'select') return e.multiple ? 'listbox' : 'combobox';
                if (tag === 'textarea') return 'textbox';
                if (tag === 'input') {
                  const known = {checkbox: 'checkbox', radio: 'radio', range: 'slider', number: 'spinbutton', search: 'searchbox'}[type];
                  if (known) return known;
                  if (!['file', 'hidden', 'color'].includes(type)) return 'textbox';
                }
                if (/^h[1-6]$/.test(tag)) return 'heading';
                if (tag === 'img' && e.getAttribute('alt')) return 'img';
                return tag === 'option' ? 'option' : '';
              };
              const editable = e => tagOf(e) === 'textarea' || e.isContentEditable || (tagOf(e) === 'input'
                && !['button', 'submit', 'reset', 'image', 'checkbox', 'radio', 'range', 'file', 'hidden', 'color'].includes(typeOf(e)));
              const nameOf = e => {
                const labelled = (e.getAttribute('aria-labelledby') || '').split(/\s+/).filter(Boolean).map(id => {
                  const root = rootOf(e);
                  const found = (root.getElementById ? root.getElementById(id) : null) || document.getElementById(id);
                  return found ? said(found) : '';
                }).join(' ');
                const button = tagOf(e) === 'input' && ['button', 'submit', 'reset'].includes(typeOf(e)) ? e.getAttribute('value') || '' : '';
                return clip(e.getAttribute('aria-label') || labelled || labelOf(e) || e.getAttribute('alt')
                  || (editable(e) || tagOf(e) === 'select' ? '' : said(e))
                  || e.getAttribute('placeholder') || e.getAttribute('title') || button || e.getAttribute('name') || '', 300);
              };
              const textOf = e => editable(e) || tagOf(e) === 'select' ? '' : clip(said(e), 400);
              const holds = (actual, wanted) => { actual = norm(actual); wanted = norm(wanted); return !wanted || (q.exact ? actual === wanted : actual.includes(wanted)); };
              const matches = e => {
                if (q.css) { try { if (!e.matches(q.css)) return false; } catch (_) { return false; } }
                return !(q.role && norm(roleOf(e)) !== norm(q.role)) && !(q.tag && tagOf(e) !== norm(q.tag))
                  && !(q.name && !holds(nameOf(e), q.name)) && !(q.text && !holds(textOf(e) || nameOf(e), q.text))
                  && !(q.label && !holds(labelOf(e), q.label)) && !(q.placeholder && !holds(e.getAttribute('placeholder'), q.placeholder))
                  && !(q.testId && !holds(e.getAttribute('data-testid') || e.getAttribute('data-test') || e.getAttribute('data-cy'), q.testId));
              };
              let found = null, total = 0, visited = 0;
              if (q.path) {
                let root = document;
                for (const part of q.path) {
                  root = part === -1 ? root && root.shadowRoot : root && root.children ? root.children[part] : null;
                  if (!root) break;
                }
                if (root && root.tagName) { found = root; total = 1; }
              } else {
                const walk = (root, depth) => {
                  if (depth > 100) return;
                  for (const e of Array.from(root.children || [])) {
                    if (found || visited++ > 50000) return;
                    if (matches(e) && total++ === q.skip) { found = e; return; }
                    if (e.shadowRoot) walk(e.shadowRoot, depth + 1);
                    walk(e, depth + 1);
                  }
                };
                walk(document, 0);
              }
              const frames = !!document.querySelector('iframe,frame');
              if (!found) return {total, frames};
              const pressable = 'button,a[href],summary,[role=button],input[type=submit],input[type=button],input[type=image]';
              const button = found.closest(pressable);
              const labels = [nameOf(found)];
              if (button) labels.push(nameOf(button), textOf(button));
              else if (q.press && found.form) {
                const submit = found.form.querySelector('button[type=submit],input[type=submit],input[type=image],button:not([type])');
                if (submit && tagOf(found) !== 'textarea') labels.push(nameOf(submit), textOf(submit));
              }
              return {total, frames, labels: labels.map(l => clip(l, 160))};
            })
            """;
    }
}
