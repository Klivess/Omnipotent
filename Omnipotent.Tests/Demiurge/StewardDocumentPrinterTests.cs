using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>Any document to PDF. The page is built here and printed by a real Chromium where this machine has one (Edge).</summary>
[Collection("DemiurgeSerial")]
public class StewardDocumentPrinterTests
{
    private static string Page(string path, string content, bool landscape = false) =>
        StewardDocumentPrinter.PageFor(path, new MemoryStream(Encoding.UTF8.GetBytes(content)), landscape)!;

    [Fact]
    public void Markdown_BecomesAPage_WithItsPicturesFoundBesideIt()
    {
        string page = Page("reports/q 4/summary.md", "# Title & more\n\n| a | b |\n|---|---|\n| 1 | 2 |\n\n- one\n- two\n\n![chart](chart.png)\n\n```\nx < y\n```", landscape: true);
        Assert.Contains("<base href=\"file:///project/reports/q%204/\">", page);
        Assert.Contains("Title &amp; more</h1>", page);
        Assert.Contains("<table>", page);
        Assert.Contains("<li>one</li>", page);
        Assert.Contains("src=\"chart.png\"", page);
        Assert.Contains("x &lt; y", page);
        Assert.Contains("A4 landscape", page);
    }

    [Fact]
    public void OtherFiles_AreShownAsTheyAre_OrRefusedWithAReason()
    {
        Assert.Contains("a &lt;b&gt;\n  c", Page("notes.txt", "a <b>\n  c").Replace("\r\n", "\n"));
        Assert.Contains("src=\"file:///project/a%23b.png\"", Page("a#b.png", ""));
        Assert.Null(StewardDocumentPrinter.PageFor("site/index.html", new MemoryStream(), false));
        Assert.Contains("Supported", Assert.Throws<NotSupportedException>(() => Page("sheet.xlsx", "x")).Message);
        Assert.Contains("not text", Assert.Throws<NotSupportedException>(() => Page("data.bin", "a\0b")).Message);
        Assert.Contains("not a readable .docx", Assert.Throws<NotSupportedException>(() => Page("a.docx", "nonsense")).Message);
    }

    private const string Ns = "xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\" xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\"";
    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    private static byte[] Docx()
    {
        var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string name, string text) { using var w = new StreamWriter(zip.CreateEntry(name).Open()); w.Write(text); }
            static string P(string text, string properties = "") => $"<w:p><w:pPr>{properties}</w:pPr><w:r><w:t xml:space=\"preserve\">{text}</w:t></w:r></w:p>";
            static string Item(string text, int num, int level) => P(text, $"<w:numPr><w:ilvl w:val=\"{level}\"/><w:numId w:val=\"{num}\"/></w:numPr>");
            Add("word/document.xml", $"<w:document {Ns}><w:body>" + P("Annual report", "<w:pStyle w:val=\"berschrift1\"/>")
                + "<w:p><w:r><w:t xml:space=\"preserve\">Plain </w:t></w:r><w:r><w:rPr><w:b/><w:i w:val=\"0\"/><w:color w:val=\"FF0000\"/></w:rPr><w:t>bold &amp; red</w:t></w:r>"
                + "<w:del><w:r><w:delText>gone</w:delText></w:r></w:del><w:hyperlink r:id=\"r1\"><w:r><w:t>a link</w:t></w:r></w:hyperlink><w:hyperlink r:id=\"r3\"><w:r><w:t>no link</w:t></w:r></w:hyperlink></w:p>"
                + Item("first", 1, 0) + Item("inner", 2, 1) + Item("second", 1, 0) + P("after the list")
                + "<w:tbl><w:tr><w:tc><w:tcPr><w:gridSpan w:val=\"2\"/></w:tcPr>" + P("wide") + "</w:tc></w:tr><w:tr><w:tc>" + P("left") + "</w:tc><w:tc>" + P("right") + "</w:tc></w:tr></w:tbl>"
                + "<w:p><w:r><w:drawing><a:blip r:embed=\"r2\"/></w:drawing></w:r></w:p></w:body></w:document>");
            Add("word/_rels/document.xml.rels", "<Relationships><Relationship Id=\"r1\" Target=\"https://example.com/?a=1&amp;b=2\"/><Relationship Id=\"r2\" Target=\"media/image1.png\"/><Relationship Id=\"r3\" Target=\"javascript:x\"/></Relationships>");
            Add("word/styles.xml", $"<w:styles {Ns}><w:style w:styleId=\"berschrift1\"><w:name w:val=\"heading 1\"/></w:style></w:styles>");
            Add("word/numbering.xml", $"<w:numbering {Ns}><w:abstractNum w:abstractNumId=\"5\"><w:lvl w:ilvl=\"0\"><w:numFmt w:val=\"decimal\"/></w:lvl></w:abstractNum>"
                + "<w:abstractNum w:abstractNumId=\"6\"><w:lvl w:ilvl=\"1\"><w:numFmt w:val=\"bullet\"/></w:lvl></w:abstractNum>"
                + "<w:num w:numId=\"1\"><w:abstractNumId w:val=\"5\"/></w:num><w:num w:numId=\"2\"><w:abstractNumId w:val=\"6\"/></w:num></w:numbering>");
            using var image = zip.CreateEntry("word/media/image1.png").Open();
            image.Write(Convert.FromBase64String(Pixel));
        }
        return bytes.ToArray();
    }

    [Fact]
    public void Word_KeepsHeadingsEmphasisListsTablesLinksAndPictures()
    {
        string page = StewardDocumentPrinter.PageFor("a.docx", new MemoryStream(Docx()), false)!;
        Assert.Contains("<h1>Annual report</h1>", page);
        Assert.Contains("<p>Plain <span style=\"color:#FF0000;\"><strong>bold &amp; red</strong></span><a href=\"https://example.com/?a=1&amp;b=2\">a link</a>no link</p>", page);
        Assert.DoesNotContain("gone", page);
        Assert.DoesNotContain("javascript", page);
        Assert.Contains("<ol><li>first<ul><li>inner</li></ul></li><li>second</li></ol><p>after the list</p>", page);
        Assert.Contains("<td colspan=\"2\"><p>wide</p>", page);
        Assert.Contains("data:image/png;base64," + Pixel, page);
    }

    [Fact]
    public void Command_PrintsBesideTheVisibleBrowser_AndQuotesTheAddress()
    {
        string command = StewardDocumentPrinter.PrintCommand("/agent-runtime/print/x", StewardDocumentPrinter.UrlOf("it's/a b.html"));
        Assert.DoesNotContain('\r', command);
        Assert.Contains("'file:///project/it%27s/a%20b.html'", command);
        Assert.Contains("--print-to-pdf='/agent-runtime/print/x/out.pdf'", command);
    }

    [Fact]
    public async Task TheTool_WritesThePdfIntoTheSharedFiles_AndCleansUp()
    {
        var (tools, steward) = StewardToolOutputTests.NewTools();
        tools.Files = new StewardFileStore(StewardFileStore.CreateDefaultOptions(minimumFreeDiskBytes: 0));
        await tools.Files.WriteTextAsync(steward, "docs/plan.md", "# Plan\n\ntext", StewardFileActor.System);
        string? command = null;
        tools.RunInComputerAsync = (c, _, _) =>
        {
            command = c;
            string id = System.Text.RegularExpressions.Regex.Match(c, @"/agent-runtime/print/(\w+)/out\.pdf").Groups[1].Value;
            string folder = StewardAgentRuntime.HostPath(steward, "commander", "print", id);
            Assert.Contains("Plan</h1>", File.ReadAllText(Path.Combine(folder, "page.html")));
            File.WriteAllText(Path.Combine(folder, "out.pdf"), "%PDF-1.7 pretend");
            return Task.FromResult(new CommanderToolResult("PDF_READY"));
        };
        var result = await tools.DispatchAsync("convert_to_pdf", JsonConvert.SerializeObject(new { path = "docs/plan.md" }), default);
        Assert.True(result.Succeeded, result.ResultText);
        Assert.Contains("docs/plan.pdf", result.ResultText);
        Assert.Equal("application/pdf", tools.Files.Stat(steward, "docs/plan.pdf")!.MimeType);
        Assert.Empty(Directory.GetDirectories(StewardAgentRuntime.HostPath(steward, "commander", "print")));

        tools.RunInComputerAsync = (_, _, _) => Task.FromResult(new CommanderToolResult("The browser printed nothing") { Succeeded = false });
        result = await tools.DispatchAsync("convert_to_pdf", JsonConvert.SerializeObject(new { path = "docs/plan.md", destination = "out/x" }), default);
        Assert.False(result.Succeeded);
        Assert.Contains("printed nothing", result.ResultText);
        Assert.Null(tools.Files.Stat(steward, "out/x.pdf"));
        Assert.False((await tools.DispatchAsync("convert_to_pdf", JsonConvert.SerializeObject(new { path = "docs/none.md" }), default)).Succeeded);
    }

    [WindowsFact]
    public async Task ARealBrowser_PrintsThePages()
    {
        string edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe");
        if (!File.Exists(edge)) return;
        string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "omni-print-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            var pages = new Dictionary<string, string>
            {
                ["word"] = StewardDocumentPrinter.PageFor("a.docx", new MemoryStream(Docx()), false)!,
                ["markdown"] = Page("a.md", "# Überschrift 😀\n\n" + string.Join("\n\n", Enumerable.Range(1, 80).Select(i => $"Paragraph {i} with **bold** and `code`."))
                    + "\n\n| Name | Value |\n|---|---|\n| one | 1 |\n", landscape: true),
            };
            foreach (var (name, page) in pages)
            {
                string html = Path.Combine(folder, name + ".html"), pdf = Path.Combine(folder, name + ".pdf");
                await File.WriteAllTextAsync(html, page);
                var info = new ProcessStartInfo(edge) { UseShellExecute = false, CreateNoWindow = true };
                foreach (string argument in new[] { "--headless=new", "--disable-gpu", "--no-first-run", "--disable-extensions", "--user-data-dir=" + Path.Combine(folder, "profile"),
                    "--allow-file-access-from-files", "--virtual-time-budget=10000", "--no-pdf-header-footer", "--print-to-pdf=" + pdf, new Uri(html).AbsoluteUri })
                    info.ArgumentList.Add(argument);
                using var browser = Process.Start(info)!;
                await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));
                byte[] bytes = await File.ReadAllBytesAsync(pdf);
                Assert.True(bytes.AsSpan().StartsWith("%PDF-"u8));
                if (Environment.GetEnvironmentVariable("OMNI_KEEP_PRINTS") is { Length: > 0 } keep) File.Copy(pdf, Path.Combine(keep, name + ".pdf"), true);
            }
        }
        finally { for (int i = 0; i < 20 && Directory.Exists(folder); i++) try { Directory.Delete(folder, true); } catch { await Task.Delay(200); } }
    }
}
