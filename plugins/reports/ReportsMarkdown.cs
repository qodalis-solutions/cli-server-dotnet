using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// A small safe markdown subset for text blocks: headings, bold, italic, inline code, code fences, lists, links and
/// paragraphs. All text is escaped first; links are never anchors (the report must hold no external URL): <c>[text](url)</c>
/// shows as <c>text (url)</c>.
/// </summary>
public static partial class ReportsMarkdown
{
    public static string Escape(string s)
    {
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s) sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&#39;", _ => c.ToString() });
        return sb.ToString();
    }

    [GeneratedRegex("`([^`]+)`", RegexOptions.CultureInvariant)] private static partial Regex CodeSpan();
    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)", RegexOptions.CultureInvariant)] private static partial Regex Link();
    [GeneratedRegex(@"\*\*([^*]+)\*\*", RegexOptions.CultureInvariant)] private static partial Regex Bold1();
    [GeneratedRegex(@"__([^_]+)__", RegexOptions.CultureInvariant)] private static partial Regex Bold2();
    [GeneratedRegex(@"(^|[^*A-Za-z0-9_])\*([^*\s][^*]*)\*(?!\*)", RegexOptions.CultureInvariant)] private static partial Regex Em1();
    [GeneratedRegex(@"(^|[^_A-Za-z0-9])_([^_\s][^_]*)_(?![A-Za-z0-9_])", RegexOptions.CultureInvariant)] private static partial Regex Em2();
    [GeneratedRegex("\u0000(\\d+)\u0000", RegexOptions.CultureInvariant)] private static partial Regex CodeSlot();
    [GeneratedRegex(@"^(#{1,6})\s+(.*)\z", RegexOptions.CultureInvariant)] private static partial Regex Heading();
    [GeneratedRegex(@"^\s*[-*+]\s+(.*)\z", RegexOptions.CultureInvariant)] private static partial Regex Ul();
    [GeneratedRegex(@"^\s*\d+[.)]\s+(.*)\z", RegexOptions.CultureInvariant)] private static partial Regex Ol();

    private static string Inline(string text)
    {
        var codes = new List<string>();
        var s = CodeSpan().Replace(Escape(text), m =>
        {
            codes.Add($"<code>{m.Groups[1].Value}</code>");
            return $"\u0000{codes.Count - 1}\u0000";
        });
        s = Link().Replace(s, m => $"{m.Groups[1].Value} ({m.Groups[2].Value})");
        s = Bold1().Replace(s, "<strong>$1</strong>");
        s = Bold2().Replace(s, "<strong>$1</strong>");
        s = Em1().Replace(s, "$1<em>$2</em>");
        s = Em2().Replace(s, "$1<em>$2</em>");
        return CodeSlot().Replace(s, m => codes[int.Parse(m.Groups[1].Value)]);
    }

    public static string Render(string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var output = new List<string>();
        var para = new List<string>();
        string? listTag = null;
        var items = new List<string>();
        void FlushPara()
        {
            if (para.Count > 0) output.Add($"<p>{Inline(string.Join(' ', para))}</p>");
            para.Clear();
        }
        void FlushList()
        {
            if (listTag != null) output.Add($"<{listTag}>{string.Concat(items.Select(i => $"<li>{Inline(i)}</li>"))}</{listTag}>");
            listTag = null;
            items = [];
        }
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                FlushPara();
                FlushList();
                var code = new List<string>();
                while (++i < lines.Length && !lines[i].StartsWith("```", StringComparison.Ordinal)) code.Add(lines[i]);
                output.Add($"<pre><code>{Escape(string.Join('\n', code))}</code></pre>");
                continue;
            }
            var h = Heading().Match(line);
            var ul = Ul().Match(line);
            var ol = Ol().Match(line);
            if (h.Success)
            {
                FlushPara();
                FlushList();
                output.Add($"<h{h.Groups[1].Length}>{Inline(h.Groups[2].Value.Trim())}</h{h.Groups[1].Length}>");
            }
            else if (ul.Success || ol.Success)
            {
                FlushPara();
                var tag = ul.Success ? "ul" : "ol";
                if (listTag != null && listTag != tag) FlushList();
                listTag ??= tag;
                items.Add((ul.Success ? ul : ol).Groups[1].Value);
            }
            else if (line.Trim() == "")
            {
                FlushPara();
                FlushList();
            }
            else
            {
                FlushList();
                para.Add(line.Trim());
            }
        }
        FlushPara();
        FlushList();
        return string.Join('\n', output);
    }
}
