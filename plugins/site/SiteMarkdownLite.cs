using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The small Markdown dialect for values of collections (port of <c>mdlite.ts</c>; <c>vectors/markdown-lite.json</c> is the contract).
/// Blocks: paragraphs, headings <c>#</c>..<c>######</c> (as h2..h6), rules, quotes, bullet and numbered lists (one line, no nesting), fenced code.
/// Inline: <c>code</c>, <c>**strong**</c>, <c>*em*</c>, links (http, https, mailto, root-relative), images (http, https, root-relative), <c>\</c> escapes.
/// Everything else, raw HTML included, is escaped text; it never writes anything but its own tags and escaped text. Linear time: one forward
/// scan, hand-written, no regular expression; only ASCII characters have a meaning (blank is U+0020 and U+0009 only).
/// </summary>
public static class SiteMarkdownLite
{
    private const string Escapable = "\\`*[]()!#_>~";
    private const char None = '\uFFFF';

    private static char At(string s, int i) => i >= 0 && i < s.Length ? s[i] : None;

    private static bool StartsAscii(string u, string prefix)
    {
        if (u.Length < prefix.Length) return false;
        for (var i = 0; i < prefix.Length; i++)
        {
            var c = u[i];
            if (c is >= 'A' and <= 'Z') c = (char)(c + 32);
            if (c != prefix[i]) return false;
        }
        return true;
    }

    /// <summary>http(s) and root-relative addresses (not <c>//</c>), and mailto when <paramref name="mail"/>; no space, control character or backslash. Schemes match in any ASCII letter case.</summary>
    public static bool IsLiteUrl(string u, bool mail)
    {
        foreach (var c in u)
            if (c <= ' ' || c == '\u007f' || c == '\\') return false;
        if (At(u, 0) == '/') return At(u, 1) != '/';
        foreach (var prefix in mail ? new[] { "http://", "https://", "mailto:" } : new[] { "http://", "https://" })
            if (StartsAscii(u, prefix)) return u.Length > prefix.Length;
        return false;
    }

    /// <summary>Index of the first stop character at or after a position, remembering the last answer so growing positions scan the text once in all.</summary>
    private sealed class Stopper(string s, Func<char, bool> isStop)
    {
        private int _from = -1, _stop = -1;
        public int Next(int p)
        {
            if (_from != -1 && p >= _from && p <= _stop) return _stop;
            var i = p;
            while (i < s.Length && !isStop(s[i])) i++;
            _from = p;
            _stop = i;
            return i;
        }
    }

    private static string Inline(string s, int depth, bool links)
    {
        var o = new StringBuilder();
        var i = 0;
        var labelStop = new Stopper(s, c => c == ']' || c == '\n');
        var urlStop = new Stopper(s, c => c == ')' || c <= ' ' || c == '\u007f');
        (int LabelEnd, int UrlEnd)? Span(int open)
        {
            var le = labelStop.Next(open + 1);
            if (At(s, le) != ']' || At(s, le + 1) != '(') return null;
            var ue = urlStop.Next(le + 2);
            return At(s, ue) == ')' ? (le, ue) : null;
        }
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '\\' && i + 1 < s.Length && Escapable.Contains(s[i + 1]))
            {
                o.Append(SiteFormat.Escape(s[i + 1].ToString()));
                i += 2;
            }
            else if (c == '`')
            {
                var j = s.IndexOf('`', i + 1);
                if (j > i + 1)
                {
                    o.Append("<code>").Append(SiteFormat.Escape(s[(i + 1)..j])).Append("</code>");
                    i = j + 1;
                }
                else { o.Append('`'); i++; }
            }
            else if (c == '*' && At(s, i + 1) == '*')
            {
                var j = s.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (depth < 3 && j > i + 2 && At(s, i + 2) != ' ' && At(s, j - 1) != ' ')
                {
                    o.Append("<strong>").Append(Inline(s[(i + 2)..j], depth + 1, links)).Append("</strong>");
                    i = j + 2;
                }
                else { o.Append("**"); i += 2; }
            }
            else if (c == '*')
            {
                var j = s.IndexOf('*', i + 1);
                if (depth < 3 && j > i + 1 && At(s, i + 1) != ' ' && At(s, j - 1) != ' ')
                {
                    o.Append("<em>").Append(Inline(s[(i + 1)..j], depth + 1, links)).Append("</em>");
                    i = j + 1;
                }
                else { o.Append('*'); i++; }
            }
            else if (c == '!' && At(s, i + 1) == '[')
            {
                var m = Span(i + 1);
                if (m is { } span && IsLiteUrl(s[(span.LabelEnd + 2)..span.UrlEnd], false))
                {
                    o.Append("<img src=\"").Append(SiteFormat.Escape(s[(span.LabelEnd + 2)..span.UrlEnd])).Append("\" alt=\"")
                        .Append(SiteFormat.Escape(s[(i + 2)..span.LabelEnd])).Append("\" loading=\"lazy\" decoding=\"async\">");
                    i = span.UrlEnd + 1;
                }
                else if (m is { } refused)
                {
                    o.Append(SiteFormat.Escape(s[i..(refused.UrlEnd + 1)]));
                    i = refused.UrlEnd + 1;
                }
                else { o.Append('!'); i++; }
            }
            else if (c == '[' && links)
            {
                var m = Span(i);
                var url = m is { } sp ? s[(sp.LabelEnd + 2)..sp.UrlEnd] : "";
                if (m is { } span && span.LabelEnd > i + 1 && IsLiteUrl(url, true))
                {
                    var external = StartsAscii(url, "http:") || StartsAscii(url, "https:");
                    o.Append("<a href=\"").Append(SiteFormat.Escape(url)).Append('"').Append(external ? " rel=\"noopener\"" : "").Append('>')
                        .Append(Inline(s[(i + 1)..span.LabelEnd], depth + 1, false)).Append("</a>");
                    i = span.UrlEnd + 1;
                }
                else if (m is { } refused)
                {
                    o.Append(SiteFormat.Escape(s[i..(refused.UrlEnd + 1)]));
                    i = refused.UrlEnd + 1;
                }
                else { o.Append('['); i++; }
            }
            else
            {
                // A run of characters that start nothing, escaped at once.
                var j = i + 1;
                while (j < s.Length && s[j] is not ('\\' or '`' or '*' or '!' or '[')) j++;
                o.Append(SiteFormat.Escape(s[i..j]));
                i = j;
            }
        }
        return o.ToString();
    }

    private static bool IsBlank(char c) => c == ' ' || c == '\t';

    private static string TrimLine(string s)
    {
        var a = 0;
        var b = s.Length;
        while (a < b && IsBlank(s[a])) a++;
        while (b > a && IsBlank(s[b - 1])) b--;
        return s[a..b];
    }

    private static bool AllBlank(string l, int from = 0)
    {
        for (var i = from; i < l.Length; i++)
            if (!IsBlank(l[i])) return false;
        return true;
    }

    private static bool IsFence(string l) => l.StartsWith("```", StringComparison.Ordinal);
    private static bool IsFenceEnd(string l) => IsFence(l) && AllBlank(l, 3);

    private static (int Level, string Text)? HeadingOf(string l)
    {
        var n = 0;
        while (At(l, n) == '#') n++;
        var k = n;
        while (At(l, k) == ' ') k++;
        if (n < 1 || n > 6 || k == n || k >= l.Length || IsBlank(l[k])) return null;
        return (n, l[k..]);
    }

    private static bool IsRule(string l)
    {
        var c = At(l, 0);
        if (c != '-' && c != '*' && c != '_') return false;
        var n = 0;
        while (At(l, n) == c) n++;
        return n >= 3 && AllBlank(l, n);
    }

    private static string? BulletOf(string l) => (At(l, 0) is '-' or '*' or '+') && At(l, 1) == ' ' ? l[2..] : null;

    private static string? OrderedOf(string l)
    {
        var n = 0;
        while (n < l.Length && l[n] is >= '0' and <= '9') n++;
        return n is >= 1 and <= 9 && At(l, n) == '.' && At(l, n + 1) == ' ' ? l[(n + 2)..] : null;
    }

    private static bool StartsBlock(string l) =>
        IsFence(l) || HeadingOf(l) != null || IsRule(l) || At(l, 0) == '>' || BulletOf(l) != null || OrderedOf(l) != null;

    /// <summary>Markdown-lite to HTML. Lone surrogates become U+FFFD first; <c>\r\n</c> and a lone <c>\r</c> are line feeds.</summary>
    public static string Render(string? text)
    {
        var lines = SiteFormat.Scrub(text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var o = new StringBuilder();
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            var head = HeadingOf(line);
            if (AllBlank(line)) i++;
            else if (IsFence(line))
            {
                var body = new List<string>();
                i++;
                while (i < lines.Length && !IsFenceEnd(lines[i])) body.Add(lines[i++]);
                i++;
                o.Append("<pre><code>").Append(SiteFormat.Escape(string.Join('\n', body))).Append("</code></pre>");
            }
            else if (head is { } h)
            {
                var level = Math.Min(h.Level + 1, 6);
                o.Append($"<h{level}>").Append(Inline(TrimLine(h.Text), 0, true)).Append($"</h{level}>");
                i++;
            }
            else if (IsRule(line)) { o.Append("<hr>"); i++; }
            else if (line[0] == '>')
            {
                var paras = new List<List<string>> { new() };
                while (i < lines.Length && At(lines[i], 0) == '>')
                {
                    var inner = lines[i][(At(lines[i], 1) == ' ' ? 2 : 1)..];
                    if (AllBlank(inner)) paras.Add([]);
                    else paras[^1].Add(TrimLine(inner));
                    i++;
                }
                o.Append("<blockquote>");
                foreach (var p in paras.Where(p => p.Count > 0)) o.Append("<p>").Append(Inline(string.Join('\n', p), 0, true)).Append("</p>");
                o.Append("</blockquote>");
            }
            else if (BulletOf(line) != null || OrderedOf(line) != null)
            {
                var bullet = BulletOf(line) != null;
                var tag = bullet ? "ul" : "ol";
                o.Append('<').Append(tag).Append('>');
                while (i < lines.Length && (bullet ? BulletOf(lines[i]) : OrderedOf(lines[i])) is { } item)
                {
                    o.Append("<li>").Append(Inline(TrimLine(item), 0, true)).Append("</li>");
                    i++;
                }
                o.Append("</").Append(tag).Append('>');
            }
            else
            {
                var para = new List<string>();
                while (i < lines.Length && !AllBlank(lines[i]) && (para.Count == 0 || !StartsBlock(lines[i]))) para.Add(TrimLine(lines[i++]));
                o.Append("<p>").Append(Inline(string.Join('\n', para), 0, true)).Append("</p>");
            }
        }
        return o.ToString();
    }
}
