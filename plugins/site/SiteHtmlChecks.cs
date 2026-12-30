using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// What the HTML of a build never contains, whoever made it (Node's <c>unsafeHtml</c>, CHOICES "Build checks are linear"): a <c>&lt;script</c> tag, a
/// <c>&lt;meta http-equiv</c>, a <c>&lt;base</c> tag, a <c>javascript:</c> address as an attribute value, an <c>&lt;iframe</c> whose <c>src</c> is not on a video host.
/// Every check takes time in proportion to the size of the page: fixed patterns are searched once, the end of a tag is one forward search per <c>&gt;</c>.
/// </summary>
internal static class SiteHtmlChecks
{
    private static readonly string[] VideoFrameSources = ["https://www.youtube-nocookie.com/", "https://player.vimeo.com/"];

    private static readonly Regex SrcAttribute = new(
        $"\\bsrc[{SiteValidation.JsWhitespaceClass}]*=[{SiteValidation.JsWhitespaceClass}]*(?:\"([^\"]*)\"|'([^']*)'|([^{SiteValidation.JsWhitespaceClass}>]+))",
        RegexOptions.IgnoreCase | RegexOptions.ECMAScript | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5));

    /// <summary>What was found (the text the error names), or null.</summary>
    public static string? UnsafeHtml(string html)
    {
        var all = StringComparison.OrdinalIgnoreCase;
        // 1. <script followed by white space, > or / or the end of the page
        for (var at = html.IndexOf("<script", all); at >= 0; at = html.IndexOf("<script", at + 1, all))
        {
            var next = at + 7;
            if (next >= html.Length || IsWhitespace(html[next]) || html[next] == '>' || html[next] == '/') return "<script>";
        }
        // 2. <meta + word boundary whose tag (up to the next >) holds http-equiv at a word boundary
        var equiv = new List<int>();
        for (var at = html.IndexOf("http-equiv", all); at >= 0; at = html.IndexOf("http-equiv", at + 1, all))
            if (at == 0 || !IsWord(html[at - 1])) equiv.Add(at);
        if (equiv.Count > 0)
        {
            var gt = new GreaterThan(html);
            var e = 0;
            for (var at = html.IndexOf("<meta", all); at >= 0; at = html.IndexOf("<meta", at + 1, all))
            {
                var from = at + 5;
                if (from < html.Length && IsWord(html[from])) continue;
                while (e < equiv.Count && equiv[e] < from) e++;
                if (e == equiv.Count) break;
                if (equiv[e] < gt.After(from)) return "http-equiv";
            }
        }
        // 3. <base followed by white space, > or /
        for (var at = html.IndexOf("<base", all); at >= 0; at = html.IndexOf("<base", at + 1, all))
        {
            var next = at + 5;
            if (next < html.Length && (IsWhitespace(html[next]) || html[next] == '>' || html[next] == '/')) return "<base>";
        }
        // 4. an attribute value that starts with javascript:, looked up backwards from each occurrence
        for (var at = html.IndexOf("javascript:", all); at >= 0; at = html.IndexOf("javascript:", at + 1, all))
        {
            var i = at - 1;
            while (i >= 0 && IsWhitespace(html[i])) i--;
            if (i >= 0 && (html[i] == '"' || html[i] == '\'')) i--;
            while (i >= 0 && IsWhitespace(html[i])) i--;
            if (i < 0 || html[i] != '=') continue;
            i--;
            while (i >= 0 && IsWhitespace(html[i])) i--;
            while (i >= 0 && (IsWord(html[i]) || html[i] is ':' or '-'))
            {
                if (IsWord(html[i])) return "a javascript: address";
                i--;
            }
        }
        // 5. every <iframe tag runs to the next >; the next search starts after it
        var frameEnd = new GreaterThan(html);
        for (var at = html.IndexOf("<iframe", all); at >= 0;)
        {
            var from = at + 7;
            if (from < html.Length && IsWord(html[from]))
            {
                at = html.IndexOf("<iframe", at + 1, all);
                continue;
            }
            var end = frameEnd.After(from);
            if (end == int.MaxValue) break;
            var src = SrcAttribute.Match(html, at, end + 1 - at);
            var value = src.Success ? SiteValidation.JsTrim(src.Groups[1].Success ? src.Groups[1].Value : src.Groups[2].Success ? src.Groups[2].Value : src.Groups[3].Value) : "";
            if (!VideoFrameSources.Any(p => value.StartsWith(p, all))) return "an <iframe> outside the video hosts";
            at = end + 1 < html.Length ? html.IndexOf("<iframe", end + 1, all) : -1;
        }
        return null;
    }

    private static bool IsWord(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_';

    private static bool IsWhitespace(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00A0' or '\u1680' or '\u2028' or '\u2029' or '\u202F' or '\u205F' or '\u3000' or '\uFEFF'
        || (c >= '\u2000' && c <= '\u200A');

    /// <summary>The position of the first <c>&gt;</c> at or after a position, for positions asked in increasing order: one search per <c>&gt;</c> (-1: none).</summary>
    private sealed class GreaterThan(string text)
    {
        private int _found = -2;

        public int After(int from)
        {
            if (_found == -1) return int.MaxValue;
            if (_found < from)
            {
                _found = from >= text.Length ? -1 : text.IndexOf('>', from);
                if (_found == -1) return int.MaxValue;
            }
            return _found;
        }
    }
}
