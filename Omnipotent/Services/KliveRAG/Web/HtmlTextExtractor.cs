using System;
using System.Collections.Generic;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Omnipotent.Services.KliveRAG.Web
{
    /// <summary>
    /// Dependency-free HTML → readable text. Strips non-content elements (script/style/nav/header/
    /// footer/svg/form), keeps heading/paragraph/list structure as line breaks, decodes entities and
    /// collapses whitespace. Deliberately simple: no DOM library (the repo ships none), good enough to
    /// feed a chunker. Output is capped so a pathological page can't blow the index, and every step is
    /// linear in the page: an opener that is never closed must not cost a scan to the end each time.
    /// </summary>
    public static class HtmlTextExtractor
    {
        private const int MaxChars = 100_000;

        private static readonly Regex DropOpen = new(
            @"<(script|style|noscript|svg|nav|header|footer|form|aside|iframe|template)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Comments = new(@"<!--.*?-->", RegexOptions.Singleline | RegexOptions.Compiled);
        private static readonly Regex BlockBreak = new(
            @"</(p|div|section|article|li|ul|ol|tr|table|h[1-6]|br|blockquote)\s*>|<br\s*/?>|<li\b[^>]*>|<h[1-6]\b[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex Tags = new(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex MultiBlank = new(@"\n[ \t]*\n[ \t\n]*", RegexOptions.Compiled);
        private static readonly Regex TitleOpen = new(@"<title\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static string ExtractTitle(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            // Only the first opener can matter: when it has no close after it, no later one has either.
            var m = TitleOpen.Match(html);
            int start = m.Success ? html.IndexOf('>', m.Index + m.Length) + 1 : 0;
            int end = start > 0 ? html.IndexOf("</title>", start, StringComparison.OrdinalIgnoreCase) : -1;
            return end >= 0 ? Collapse(WebUtility.HtmlDecode(html[start..end])).Trim() : "";
        }

        public static string ExtractText(string html)
        {
            if (string.IsNullOrEmpty(html)) return "";
            string s = ReplaceEndingIn("-->", Comments, html, " ");
            s = DropBlocks(s);
            s = ReplaceEndingIn(">", BlockBreak, s, "\n");   // turn block boundaries into line breaks before stripping tags
            s = ReplaceEndingIn(">", Tags, s, "");
            s = WebUtility.HtmlDecode(s);
            s = s.Replace("\r", "");
            s = MultiBlank.Replace(s, "\n\n");
            s = CollapseInlineSpaces(s).Trim();
            if (s.Length > MaxChars) s = s.Substring(0, MaxChars) + "\n…[truncated]";
            return s;
        }

        /// <summary>Replaces every match of a pattern whose matches all end in <paramref name="terminator"/>. The text
        /// after the last terminator can hold no match and is left out of the search, so no opener scans it in vain.</summary>
        private static string ReplaceEndingIn(string terminator, Regex pattern, string s, string replacement)
        {
            int last = s.LastIndexOf(terminator, StringComparison.Ordinal);
            if (last < 0) return s;
            int end = last + terminator.Length;
            return string.Concat(pattern.Replace(s[..end], replacement), s.AsSpan(end));
        }

        /// <summary>Replaces each non-content element, up to its first closing tag, with a space. Openers that are
        /// never closed stay, and once a name has no closing tag ahead it is not searched for again.</summary>
        private static string DropBlocks(string s)
        {
            var sb = new StringBuilder(s.Length);
            var unclosed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int copied = 0, next;
            for (var m = DropOpen.Match(s); m.Success; m = DropOpen.Match(s, next))
            {
                next = m.Index + m.Length;
                string name = m.Groups[1].Value;
                if (unclosed.Contains(name)) continue;
                int openEnd = s.IndexOf('>', next);
                if (openEnd < 0) break;
                string close = "</" + name + ">";
                int end = s.IndexOf(close, openEnd + 1, StringComparison.OrdinalIgnoreCase);
                if (end < 0) { unclosed.Add(name); continue; }
                sb.Append(s, copied, m.Index - copied).Append(' ');
                copied = next = end + close.Length;
            }
            return sb.Append(s, copied, s.Length - copied).ToString();
        }

        private static string CollapseInlineSpaces(string s)
        {
            var sb = new StringBuilder(s.Length);
            foreach (var line in s.Split('\n'))
            {
                string t = Collapse(line).Trim();
                sb.Append(t).Append('\n');
            }
            return sb.ToString();
        }

        private static string Collapse(string s)
        {
            var sb = new StringBuilder(s.Length);
            bool space = false;
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c)) { if (!space) { sb.Append(' '); space = true; } }
                else { sb.Append(c); space = false; }
            }
            return sb.ToString();
        }
    }
}
