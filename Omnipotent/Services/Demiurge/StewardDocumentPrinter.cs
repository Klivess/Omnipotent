using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Markdig;

namespace Omnipotent.Services.Demiurge;

/// <summary>
/// Turns a file into a page the agent's own Chromium prints to PDF. The computer has the browser and the fonts
/// already, so nothing is installed for it, and the print runs beside the visible browser without touching it.
/// </summary>
internal static class StewardDocumentPrinter
{
    internal const string FolderName = "print";
    internal const string ReadyMarker = "PDF_READY";
    internal const int MaxSourceBytes = 50 * 1024 * 1024;
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().DisableHtml().Build();
    /// <summary>The one tag Markdown cannot say otherwise inside a table. In code it stays what it is.</summary>
    private static readonly Regex LineBreaks = new(@"<(pre|code)\b.*?</\1>|&lt;br\s*/?&gt;", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly HashSet<string> Images = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".svg", ".bmp" };

    /// <summary>A file of the Steward volume as the browser in the computer opens it.</summary>
    internal static string UrlOf(string volumePath) =>
        "file:///project/" + string.Join('/', volumePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

    /// <summary>
    /// What a page may do while it is printed. The file may come from anywhere, and the browser that prints it reads every
    /// file of the Steward, sign-ins included: so no script runs, nothing is framed or fetched, and only pictures, styles and
    /// fonts are loaded, from the Steward's files or over https.
    /// </summary>
    internal const string Rules = "<meta charset=\"utf-8\"><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; script-src 'none'; "
        + "img-src file: data: https:; style-src 'unsafe-inline' file: data: https:; font-src file: data: https:; form-action 'none'\">";

    /// <summary>
    /// The page to print for a file. Throws <see cref="NotSupportedException"/> with a message for the agent when the file is
    /// of a kind this cannot show.
    /// </summary>
    internal static string PageFor(string volumePath, Stream source, bool landscape)
    {
        string name = Path.GetFileName(volumePath), extension = Path.GetExtension(name).ToLowerInvariant();
        if (extension is ".html" or ".htm") return Guarded(volumePath, TextOfHtml(source), landscape);
        if (Images.Contains(extension))
            return Page(volumePath, name, landscape, $"<img class=\"whole\" src=\"{WebUtility.HtmlEncode(UrlOf(volumePath))}\">");
        if (extension == ".docx") return Page(volumePath, name, landscape, new WordDocument(source).ToHtml());
        if (extension is ".doc" or ".odt" or ".rtf" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".pdf")
            throw new NotSupportedException($"{extension} files cannot be converted. Supported: md, html, txt and other plain text, docx, and images.");
        string text;
        try
        {
            using var reader = new StreamReader(source, new UTF8Encoding(false, throwOnInvalidBytes: true));
            text = reader.ReadToEnd();
        }
        catch (DecoderFallbackException) { text = "\0"; }
        if (text.Contains('\0'))
            throw new NotSupportedException($"{name} is not text. Supported: md, html, txt and other plain text, docx, and images.");
        return Page(volumePath, name, landscape, extension is ".md" or ".markdown"
            ? LineBreaks.Replace(Markdown.ToHtml(text, Pipeline), found => found.Value[0] == '<' ? found.Value : "<br>")
            : $"<pre class=\"plain\">{WebUtility.HtmlEncode(text)}</pre>");
    }

    /// <summary>Relative pictures and links are meant from the file's own folder, not from where the printed page lies.</summary>
    private static string Base(string volumePath)
    {
        int slash = volumePath.LastIndexOf('/');
        return $"<base href=\"{(slash < 0 ? "file:///project/" : UrlOf(volumePath[..slash]) + "/")}\">";
    }

    private static readonly Regex Doctype = new(@"^\s*(?:(?:<!--.*?-->|<\?[^>]*>)\s*)*<!doctype[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>An HTML file under the <see cref="Rules"/>, which have to stand before anything of its own; only its doctype
    /// stays first, for without it in front the browser lays the page out as in the nineties.</summary>
    private static string Guarded(string volumePath, string html, bool landscape)
    {
        // The rules do not stop a page from sending the browser on to another one, which would have none. That takes an attribute
        // of this name; written like this it is none, and reads the same wherever it is part of the text.
        html = Regex.Replace(html, "http-equiv", found => found.Value.Replace("-", "&#45;"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        string first = Doctype.Match(html).Value;
        return first + Rules + (Regex.IsMatch(html, @"<base\b", RegexOptions.IgnoreCase) ? "" : Base(volumePath))
            + (landscape ? "<style>@page { size: A4 landscape; }</style>" : "") + html[first.Length..];
    }

    /// <summary>The text of an HTML file, whatever encoding it says it is in.</summary>
    private static string TextOfHtml(Stream source)
    {
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        byte[] bytes = copy.ToArray();
        string stated = Regex.Match(Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 2048)), @"charset\s*=\s*[""']?\s*([\w-]+)", RegexOptions.IgnoreCase).Groups[1].Value;
        Encoding? encoding = null;
        try { if (stated.Length > 0) encoding = CodePagesEncodingProvider.Instance.GetEncoding(stated) ?? Encoding.GetEncoding(stated); }
        catch (ArgumentException) { }
        if (encoding is null or UTF8Encoding)
        {
            try { return ReadAs(new UTF8Encoding(false, throwOnInvalidBytes: true)); }
            catch (DecoderFallbackException) { encoding = CodePagesEncodingProvider.Instance.GetEncoding(1252) ?? Encoding.Latin1; }
        }
        return ReadAs(encoding);

        string ReadAs(Encoding with)
        {
            using var reader = new StreamReader(new MemoryStream(bytes), with, detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
    }

    private static string Page(string volumePath, string title, bool landscape, string body)
    {
        return $$"""
            <!doctype html><html><head>{{Rules}}{{Base(volumePath)}}<title>{{WebUtility.HtmlEncode(title)}}</title><style>
            @page { size: A4{{(landscape ? " landscape" : "")}}; margin: 18mm 16mm; }
            * { box-sizing: border-box; }
            body { margin: 0; font: 11pt/1.5 "Liberation Sans", Arial, "Noto Sans", "Noto Color Emoji", sans-serif; color: #111; overflow-wrap: break-word; }
            h1, h2, h3, h4, h5, h6 { line-height: 1.25; margin: 1.2em 0 .5em; break-after: avoid; }
            h1 { font-size: 20pt; } h2 { font-size: 16pt; } h3 { font-size: 13pt; } h4, h5, h6 { font-size: 11pt; }
            body > :first-child { margin-top: 0; }
            p, ul, ol, table, blockquote, pre { margin: 0 0 .8em; } li > ul, li > ol { margin: 0; }
            img { max-width: 100%; } img.whole { display: block; margin: auto; max-height: {{(landscape ? "173mm" : "260mm")}}; }
            table { border-collapse: collapse; max-width: 100%; } th, td { border: 1px solid #bbb; padding: 4px 8px; text-align: left; vertical-align: top; }
            td p, th p { margin: 0; } tr, img { break-inside: avoid; } thead { display: table-header-group; }
            pre, code { font-family: "Liberation Mono", Consolas, monospace; font-size: 9.5pt; }
            pre { white-space: pre-wrap; background: #f5f5f5; padding: 8px 10px; } pre.plain { background: none; padding: 0; }
            blockquote { border-left: 3px solid #bbb; padding-left: 12px; color: #444; } hr { border: 0; border-top: 1px solid #bbb; }
            </style></head><body>
            {{body}}
            </body></html>
            """;
    }

    /// <summary>How the printing browser is started, but for its profile, the target and what a container needs.</summary>
    internal const string BrowserFlags = "--headless=new --disable-gpu --disable-extensions --no-first-run --no-default-browser-check --virtual-time-budget=10000 --no-pdf-header-footer";

    /// <summary>The command that prints <paramref name="url"/> to out.pdf in <paramref name="folder"/>, both as the computer sees them.</summary>
    internal static string PrintCommand(string folder, string url) => $$"""
        t=$(mktemp -d); trap 'rm -rf "$t"' EXIT
        # Under a name of its own: whatever looks after the visible browser goes by the process name "chromium",
        # and would take this one for it, or end it with it.
        ln -s /usr/lib/chromium/chromium "$t/pdf-printer"
        for browser in "$t/pdf-printer" chromium; do
          timeout --kill-after=5 90 "$browser" {{BrowserFlags}} --no-sandbox --disable-dev-shm-usage --user-data-dir="$t/profile" \
            --print-to-pdf='{{folder}}/out.pdf' '{{url.Replace("'", "%27")}}' > "$t/log" 2>&1 </dev/null
          [ -s '{{folder}}/out.pdf' ] && { echo {{ReadyMarker}}; exit 0; }
        done
        echo 'The browser printed nothing:' >&2; tail -n 5 "$t/log" >&2; exit 1
        """.Replace("\r\n", "\n");

    /// <summary>
    /// The text, pictures and tables of a Word file as HTML. Its flow and emphasis are kept; page headers, footnotes
    /// and exact positions are not.
    /// </summary>
    private sealed class WordDocument
    {
        private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";

        private readonly ZipArchive zip;
        private readonly XElement body;
        private readonly Dictionary<string, string> targets;
        private readonly Dictionary<string, int> headings;
        private readonly HashSet<(string Num, string Level)> numbered = new();

        public WordDocument(Stream source)
        {
            try { zip = new ZipArchive(source, ZipArchiveMode.Read); }
            catch (InvalidDataException) { throw new NotSupportedException("This is not a readable .docx file."); }
            body = Part("word/document.xml")?.Root?.Element(W + "body") ?? throw new NotSupportedException("This .docx file has no document in it.");
            targets = Part("word/_rels/document.xml.rels")?.Root?.Elements()
                .GroupBy(e => (string?)e.Attribute("Id") ?? "").ToDictionary(g => g.Key, g => (string?)g.First().Attribute("Target") ?? "") ?? new();
            headings = (Part("word/styles.xml")?.Root?.Elements(W + "style") ?? [])
                .Select(s => (ID: Value(s, "styleId"), Name: (Value(s.Element(W + "name")) ?? "").ToLowerInvariant()))
                .Where(s => s.ID != null).GroupBy(s => s.ID!).ToDictionary(g => g.Key, g => HeadingLevel(g.First().Name));
            if (Part("word/numbering.xml")?.Root is { } numbering)
            {
                var kinds = numbering.Elements(W + "abstractNum").GroupBy(a => Value(a, "abstractNumId") ?? "").ToDictionary(g => g.Key, g => g.First());
                foreach (var num in numbering.Elements(W + "num"))
                    if (kinds.TryGetValue(Value(num.Element(W + "abstractNumId")) ?? "", out var kind))
                        foreach (var level in kind.Elements(W + "lvl"))
                            if (Value(level.Element(W + "numFmt")) is not (null or "bullet" or "none"))
                                numbered.Add((Value(num, "numId") ?? "", Value(level, "ilvl") ?? "0"));
            }
        }

        public string ToHtml()
        {
            var html = new StringBuilder();
            Blocks(body, html);
            return html.ToString();
        }

        private static int HeadingLevel(string name) => name == "title" ? 1
            : name.StartsWith("heading ") && int.TryParse(name["heading ".Length..], out int level) ? Math.Clamp(level, 1, 6) : 0;

        private static string? Value(XElement? element, string name = "val") => (string?)element?.Attribute(W + name);

        private XDocument? Part(string path)
        {
            if (Read(path) is not { } bytes) return null;
            using var reader = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            try { return XDocument.Load(reader, LoadOptions.PreserveWhitespace); }
            catch (XmlException) { throw new NotSupportedException("This .docx file is damaged."); }
        }

        private byte[]? Read(string path)
        {
            if (zip.GetEntry(path) is not { } entry) return null;
            using var stream = entry.Open();
            // Counted while unpacking: the size the archive states can be anything.
            byte[] buffer = new byte[81920];
            var bytes = new MemoryStream();
            for (int read; (read = stream.Read(buffer)) > 0;)
            {
                if (bytes.Length + read > MaxSourceBytes) throw new NotSupportedException("This .docx file is too large.");
                bytes.Write(buffer, 0, read);
            }
            return bytes.ToArray();
        }

        private void Blocks(XElement parent, StringBuilder html)
        {
            var open = new Stack<string>(); // the lists around the current item, innermost last
            foreach (var block in parent.Elements())
            {
                var numbering = block.Name == W + "p" ? block.Element(W + "pPr")?.Element(W + "numPr") : null;
                string? num = Value(numbering?.Element(W + "numId"));
                if (num is null or "0")
                {
                    while (open.Count > 0) html.Append("</li></").Append(open.Pop()).Append('>');
                    if (block.Name == W + "p") Paragraph(block, html);
                    else if (block.Name == W + "tbl") Table(block, html);
                    else if (block.Name == W + "sdt" && block.Element(W + "sdtContent") is { } content) Blocks(content, html);
                    continue;
                }
                string level = Value(numbering!.Element(W + "ilvl")) ?? "0";
                int depth = int.TryParse(level, out int d) ? Math.Clamp(d, 0, 8) + 1 : 1;
                while (open.Count > depth) html.Append("</li></").Append(open.Pop()).Append('>');
                if (open.Count == depth) html.Append("</li><li>");
                while (open.Count < depth)
                {
                    open.Push(numbered.Contains((num, level)) ? "ol" : "ul");
                    html.Append('<').Append(open.Peek()).Append("><li>");
                }
                Runs(block, html);
            }
            while (open.Count > 0) html.Append("</li></").Append(open.Pop()).Append('>');
        }

        private void Paragraph(XElement paragraph, StringBuilder html)
        {
            var properties = paragraph.Element(W + "pPr");
            int heading = headings.GetValueOrDefault(Value(properties?.Element(W + "pStyle")) ?? "");
            string align = Value(properties?.Element(W + "jc")) switch { "center" => "center", "right" or "end" => "right", "both" => "justify", _ => "" };
            string style = (align.Length > 0 ? $"text-align:{align};" : "") + (On(properties, "pageBreakBefore") ? "break-before:page;" : "");
            var inner = new StringBuilder();
            Runs(paragraph, inner);
            string tag = heading > 0 ? "h" + heading : "p";
            html.Append('<').Append(tag).Append(style.Length > 0 ? $" style=\"{style}\"" : "").Append('>')
                .Append(inner.Length == 0 ? "&nbsp;" : inner).Append("</").Append(tag).Append(">\n");
        }

        private void Table(XElement table, StringBuilder html)
        {
            html.Append("<table>");
            foreach (var row in table.Elements(W + "tr"))
            {
                html.Append("<tr>");
                foreach (var cell in row.Elements(W + "tc"))
                {
                    var properties = cell.Element(W + "tcPr");
                    // The lower part of a cell that spans rows: shown empty, so the columns stay in line.
                    html.Append(int.TryParse(Value(properties?.Element(W + "gridSpan")), out int span) && span is > 1 and < 200 ? $"<td colspan=\"{span}\">" : "<td>");
                    Blocks(cell, html);
                    html.Append("</td>");
                }
                html.Append("</tr>");
            }
            html.Append("</table>\n");
        }

        private static bool On(XElement? properties, string name) =>
            properties?.Element(W + name) is { } element && Value(element) is not ("0" or "false" or "none");

        private void Runs(XElement parent, StringBuilder html)
        {
            foreach (var child in parent.Elements())
            {
                if (child.Name == W + "r") Run(child, html);
                else if (child.Name == W + "hyperlink")
                {
                    string target = targets.GetValueOrDefault((string?)child.Attribute(R + "id") ?? "") ?? "";
                    bool link = target.StartsWith("http://") || target.StartsWith("https://") || target.StartsWith("mailto:");
                    if (link) html.Append("<a href=\"").Append(WebUtility.HtmlEncode(target)).Append("\">");
                    Runs(child, html);
                    if (link) html.Append("</a>");
                }
                // Inserted text counts, deleted text (w:del) does not.
                else if (child.Name == W + "ins" || child.Name == W + "smartTag") Runs(child, html);
                else if (child.Name == W + "sdt" && child.Element(W + "sdtContent") is { } content) Runs(content, html);
            }
        }

        private void Run(XElement run, StringBuilder html)
        {
            var inner = new StringBuilder();
            foreach (var part in run.Elements())
            {
                if (part.Name == W + "t") inner.Append(WebUtility.HtmlEncode(part.Value));
                else if (part.Name == W + "tab") inner.Append("&emsp;");
                else if (part.Name == W + "noBreakHyphen") inner.Append("&#8209;");
                else if (part.Name == W + "br" || part.Name == W + "cr")
                    inner.Append(Value(part, "type") == "page" ? "<span style=\"display:block;break-after:page\"></span>" : "<br>");
                else if (part.Name == W + "drawing")
                    foreach (var picture in part.Descendants(A + "blip"))
                        inner.Append(Picture(targets.GetValueOrDefault((string?)picture.Attribute(R + "embed") ?? "") ?? ""));
            }
            if (inner.Length == 0) return;
            var properties = run.Element(W + "rPr");
            var style = new StringBuilder();
            if (Value(properties?.Element(W + "color")) is { Length: 6 } color && color.All(Uri.IsHexDigit)) style.Append($"color:#{color};");
            if (int.TryParse(Value(properties?.Element(W + "sz")), out int halfPoints) && halfPoints is > 4 and < 400)
                style.Append(FormattableString.Invariant($"font-size:{halfPoints / 2.0}pt;"));
            string open = "", close = "";
            void Wrap(string tag, string attributes = "") { open += $"<{tag}{attributes}>"; close = $"</{tag}>" + close; }
            if (style.Length > 0) Wrap("span", $" style=\"{style}\"");
            if (On(properties, "b")) Wrap("strong");
            if (On(properties, "i")) Wrap("em");
            if (On(properties, "u")) Wrap("u");
            if (On(properties, "strike")) Wrap("s");
            if (Value(properties?.Element(W + "vertAlign")) is "superscript" or "subscript")
                Wrap(Value(properties!.Element(W + "vertAlign")) == "superscript" ? "sup" : "sub");
            html.Append(open).Append(inner).Append(close);
        }

        private string Picture(string target)
        {
            string? type = Path.GetExtension(target).ToLowerInvariant() switch
            {
                ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif",
                ".webp" => "image/webp", ".bmp" => "image/bmp", ".svg" => "image/svg+xml", _ => null,
            };
            string path = target.StartsWith('/') ? target.TrimStart('/') : "word/" + target;
            return type == null || Read(path) is not { } bytes ? "[picture]"
                : $"<img src=\"data:{type};base64,{Convert.ToBase64String(bytes)}\">";
        }
    }
}
