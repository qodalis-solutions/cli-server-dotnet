namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// What the HTML of a build never contains, whoever made it (Node's <c>unsafeHtml</c>, CHOICES "Build checks are linear"): a <c>&lt;script</c> tag, a
/// <c>&lt;meta http-equiv</c>, a <c>&lt;base</c> tag, a <c>javascript:</c> address as an attribute value, an <c>&lt;iframe</c> whose <c>src</c> is not on a video host.
/// Every check takes time in proportion to the size of the page: fixed patterns are searched once, the end of a tag is one forward search per <c>&gt;</c>.
/// </summary>
internal static class SiteHtmlChecks
{
    private static readonly string[] VideoFrameSources = ["https://www.youtube-nocookie.com/", "https://player.vimeo.com/"];

    /// <summary>What was found (the text the error names), or null.</summary>
    public static string? UnsafeHtml(string html, bool scriptsChecked = false)
    {
        var all = StringComparison.OrdinalIgnoreCase;
        // 1. <script followed by white space, > or / or the end of the page (not when the built-page scan has judged the scripts)
        if (!scriptsChecked)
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
            var value = SiteValidation.JsTrim(AttributeValue(html, from, end, "src"));
            if (!VideoFrameSources.Any(p => value.StartsWith(p, all))) return "an <iframe> outside the video hosts";
            at = end + 1 < html.Length ? html.IndexOf("<iframe", end + 1, all) : -1;
        }
        return null;
    }

    /// <summary>
    /// The value of the first attribute called <paramref name="name"/> (case-insensitive, the whole attribute name: <c>data-src</c> is not <c>src</c>) in the tag text
    /// <c>html[from, end)</c>, or "" when it has none or no value (rule 14d). One pass over the tag: names run to white space, <c>=</c>, <c>/</c> or <c>&gt;</c>;
    /// a value is <c>"..."</c>, <c>'...'</c> or runs to white space.
    /// </summary>
    private static string AttributeValue(string html, int from, int end, string name)
    {
        var i = from;
        while (i < end)
        {
            while (i < end && (IsWhitespace(html[i]) || html[i] == '/')) i++;
            var start = i;
            while (i < end && !(IsWhitespace(html[i]) || html[i] is '=' or '/' or '>')) i++;
            var attribute = html.AsSpan(start, i - start);
            while (i < end && IsWhitespace(html[i])) i++;
            var value = "";
            if (i < html.Length && html[i] == '=')
            {
                i++;
                while (i < end && IsWhitespace(html[i])) i++;
                var quote = i < html.Length ? html[i] : '\0';
                if (quote is '"' or '\'')
                {
                    var stop = i + 1;
                    while (stop < end && html[stop] != quote) stop++;
                    value = html.Substring(i + 1, Math.Min(stop, html.Length) - (i + 1));
                    i = stop + 1;
                }
                else
                {
                    var valueStart = i;
                    while (i < end && !IsWhitespace(html[i])) i++;
                    value = html.Substring(valueStart, i - valueStart);
                }
            }
            if (SameAscii(attribute, name)) return value;
            if (i == start) i++;
        }
        return "";
    }

    /// <summary>The attribute name against a lower-case ASCII name, ignoring the case of ASCII letters only (as <c>toLowerCase</c> does for these letters; <c>ſ</c> is not <c>s</c>).</summary>
    private static bool SameAscii(ReadOnlySpan<char> attribute, string name)
    {
        if (attribute.Length != name.Length) return false;
        for (var k = 0; k < name.Length; k++)
        {
            var c = attribute[k];
            if (c is >= 'A' and <= 'Z') c = (char)(c + 32);
            if (c != name[k]) return false;
        }
        return true;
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
