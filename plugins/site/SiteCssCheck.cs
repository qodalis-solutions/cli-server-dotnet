using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>A problem of a stylesheet: the stable <see cref="Code"/> and the line (from 1).</summary>
public sealed record SiteCssIssue(string Code, string Message, int Line);

/// <summary>
/// The stylesheet of a theme or a block pack, checked and rewritten in one pass over a tokenizer (port of the engine's <c>css-check.ts</c>; <c>vectors/site-theme/css.json</c>): comments, strings, escapes
/// and <c>url(...)</c> are understood, so nothing is found or missed by pattern matching on the raw text. Refused: <c>@import</c>, a <c>url()</c> that is not a file of the package, a <c>data:</c>
/// image that is not a picture or a <c>#fragment</c> that is not an id; <c>expression()</c>, <c>behavior</c>, <c>-moz-binding</c>, <c>progid</c>; the functions that load an address without <c>url()</c>;
/// <c>attr()</c> as an address; a <c>&lt;</c> outside a string; unbalanced brackets. The output is written token by token (idents decoded and written again, comments as <c>/**/</c>, strings and
/// addresses quoted again), so the browser reads exactly what was checked, and it never holds <c>&lt;</c>.
/// </summary>
public static class SiteCssCheck
{
    private const int MaxErrors = 50;
    private static readonly HashSet<string> ForbiddenFunctions = new(StringComparer.Ordinal) { "expression", "image-set", "src", "image", "cross-fade" };
    private static readonly HashSet<string> ForbiddenProperties = new(StringComparer.Ordinal) { "behavior", "-ms-behavior", "-moz-binding", "progid" };
    private static readonly Regex DataImage = new(@"^data:image/(?:png|jpe?g|gif|webp|avif|svg\+xml)[;,]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Scheme = new(@"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.CultureInvariant);
    private static readonly Regex VendorPrefix = new(@"^-(?:webkit|moz|ms|o|khtml)-", RegexOptions.CultureInvariant);
    private static readonly Regex FragmentOnly = new(@"^#[A-Za-z][A-Za-z0-9_-]*$", RegexOptions.CultureInvariant);
    private static readonly Regex FragmentOk = new(@"^#[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);
    private static readonly Regex PackagePath = new(@"^(?:assets/[a-z0-9._/-]+|fonts/[a-z0-9._-]+)$", RegexOptions.CultureInvariant);

    private static bool IsWs(char c) => c is ' ' or '\t' or '\r' or '\n' or '\f';
    private static bool IsDigit(char c) => c is >= '0' and <= '9';
    private static bool IsHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
    private static bool IsNameStart(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_' || c >= 0x80;
    private static bool IsNameChar(char c) => IsNameStart(c) || IsDigit(c) || c == '-';
    private static bool IsNewline(char c) => c is '\n' or '\r' or '\f';

    private static string Unprefix(string name) => VendorPrefix.Replace(name, "", 1);

    private static string Hex(int code) => code.ToString("x", CultureInfo.InvariantCulture);

    private static string CodePointString(int cp) => cp is >= 0xd800 and <= 0xdfff ? ((char)cp).ToString() : char.ConvertFromUtf32(cp);

    private static List<int> CodePoints(string value)
    {
        var list = new List<int>();
        for (var k = 0; k < value.Length; k++)
        {
            if (char.IsHighSurrogate(value[k]) && k + 1 < value.Length && char.IsLowSurrogate(value[k + 1])) { list.Add(char.ConvertToUtf32(value[k], value[k + 1])); k++; }
            else list.Add(value[k]);
        }
        return list;
    }

    private static string EscapeIdent(string value, bool hash = false)
    {
        var sb = new StringBuilder();
        var chars = CodePoints(value);
        for (var i = 0; i < chars.Count; i++)
        {
            var cp = chars[i];
            var c = cp > 0xffff ? '\uFFFF' : (char)cp; // an astral character is a name character (>= 0x80)
            var isStart = IsNameStart(c);
            if (isStart || (i > 0 && IsNameChar(c)) || (hash && IsNameChar(c))) sb.Append(CodePointString(cp));
            else if (!hash && cp == '-' && i == 0 && chars.Count > 1 && !(chars[1] is >= '0' and <= '9')) sb.Append('-');
            else sb.Append('\\').Append(Hex(cp)).Append(' ');
        }
        return sb.ToString();
    }

    /// <summary>A CSS string literal for <paramref name="value"/> (no <c>&lt;</c>, so it can sit in a <c>&lt;style&gt;</c> element).</summary>
    public static string Quote(string value)
    {
        var sb = new StringBuilder("\"");
        foreach (var cp in CodePoints(value))
        {
            if (cp is '"' or '\\') sb.Append('\\').Append((char)cp);
            else if (cp == '<' || cp < 0x20 || cp == 0x7f) sb.Append('\\').Append(Hex(cp)).Append(' ');
            else sb.Append(CodePointString(cp));
        }
        return sb.Append('"').ToString();
    }

    /// <summary>An address safe inside <c>url("...")</c>: anything but the unreserved and a few URL characters is percent-encoded as UTF-8 (the engine's <c>cssUrl</c>).</summary>
    public static string CssUrl(string url)
    {
        var sb = new StringBuilder();
        foreach (var cp in CodePoints(url))
        {
            if (cp < 0x80 && IsUrlSafe((char)cp)) { sb.Append((char)cp); continue; }
            if (cp is >= 0xd800 and <= 0xdfff) { sb.Append("%EF%BF%BD"); continue; }
            foreach (var b in Encoding.UTF8.GetBytes(char.ConvertFromUtf32(cp))) sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static bool IsUrlSafe(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.' or '_' or '~' or '/' or ':' or '@' or '!' or '$' or '&' or '*' or '+' or ',' or ';' or '=' or '?' or '#' or '%' or '[' or ']';

    private sealed class Bracket(char c, bool attr, int at)
    {
        public char C { get; } = c;
        public bool Attr { get; } = attr;
        public int At { get; } = at;
    }

    /// <summary>Checks a stylesheet and rewrites it; the css is only usable when there are no errors.</summary>
    /// <param name="input">The stylesheet.</param>
    /// <param name="baseDir">The package folder the stylesheet lives in (<c>css</c>): <c>url()</c> paths are relative to it.</param>
    /// <param name="resolve">The built address of a package file (<c>assets/x.svg</c>), or null when the package has no such file.</param>
    public static (string Css, IReadOnlyList<SiteCssIssue> Errors) Process(string input, string? baseDir, Func<string, string?> resolve)
    {
        var errors = new List<SiteCssIssue>();
        var o = new StringBuilder();
        var s = input.Length > 0 && input[0] == '\uFEFF' ? input[1..] : input;
        var n = s.Length;
        var lineStarts = new List<int> { 0 };
        for (var k = 0; k < n; k++) if (s[k] == '\n') lineStarts.Add(k + 1);
        int LineOf(int pos)
        {
            var lo = 0;
            var hi = lineStarts.Count - 1;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) >> 1;
                if (lineStarts[mid] <= pos) lo = mid; else hi = mid - 1;
            }
            return lo + 1;
        }
        void Fail(int pos, string code, string message)
        {
            if (errors.Count < MaxErrors) errors.Add(new SiteCssIssue(code, message, LineOf(pos)));
        }
        var dir = (baseDir ?? "css").Trim('/');
        char At(int k) => k >= 0 && k < n ? s[k] : '\0';
        bool Has(int k) => k >= 0 && k < n;

        for (var k = 0; k < n; k++)
        {
            var c = s[k];
            if ((c < 0x20 && c != 9 && c != 10 && c != 12 && c != 13) || c == 0x7f)
            {
                Fail(k, "css_invalid_character", "The stylesheet holds a control character.");
                return ("", errors);
            }
        }

        var i = 0;

        // At a backslash: the escape's character and the index after it, or null when it is not an escape (a backslash and a line break).
        (string Ch, int Next)? EscapeAt(int p)
        {
            if (At(p) != '\\' || p + 1 >= n || IsNewline(s[p + 1])) return null;
            if (IsHex(s[p + 1]))
            {
                var q = p + 1;
                var hex = new StringBuilder();
                while (q < n && hex.Length < 6 && IsHex(s[q])) hex.Append(s[q++]);
                if (q < n && IsWs(s[q])) q += s[q] == '\r' && At(q + 1) == '\n' ? 2 : 1;
                var cp = int.Parse(hex.ToString(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
                return (cp == 0 || cp > 0x10ffff || (cp >= 0xd800 && cp <= 0xdfff) ? "\uFFFD" : CodePointString(cp), q);
            }
            if (char.IsHighSurrogate(s[p + 1]) && p + 2 < n && char.IsLowSurrogate(s[p + 2])) return (s.Substring(p + 1, 2), p + 3);
            return (s[p + 1].ToString(), p + 2);
        }
        bool StartsIdent(int p)
        {
            if (!Has(p)) return false;
            var c = s[p];
            if (IsNameStart(c)) return true;
            if (c == '\\') return EscapeAt(p) != null;
            if (c == '-')
            {
                var d = At(p + 1);
                return Has(p + 1) && (IsNameStart(d) || d == '-' || (d == '\\' && EscapeAt(p + 1) != null));
            }
            return false;
        }
        (string Value, int Next) ReadName(int p)
        {
            var sb = new StringBuilder();
            while (p < n)
            {
                var ch = s[p];
                if (IsNameChar(ch)) { sb.Append(ch); p++; }
                else if (ch == '\\')
                {
                    var e = EscapeAt(p);
                    if (e == null) break;
                    sb.Append(e.Value.Ch);
                    p = e.Value.Next;
                }
                else break;
            }
            return (sb.ToString(), p);
        }
        int SkipTrivia(int p)
        {
            while (p < n)
            {
                if (IsWs(s[p])) p++;
                else if (s[p] == '/' && At(p + 1) == '*')
                {
                    var end = s.IndexOf("*/", p + 2, StringComparison.Ordinal);
                    if (end == -1) return n;
                    p = end + 2;
                }
                else break;
            }
            return p;
        }
        (string Value, int Next, bool Ok) ReadString(int p)
        {
            var quote = s[p];
            var q = p + 1;
            var sb = new StringBuilder();
            while (q < n)
            {
                var ch = s[q];
                if (ch == quote) return (sb.ToString(), q + 1, true);
                if (IsNewline(ch)) return (sb.ToString(), q, false);
                if (ch == '\\')
                {
                    if (q + 1 >= n) return (sb.ToString(), n, false);
                    if (IsNewline(s[q + 1])) { q += s[q + 1] == '\r' && At(q + 2) == '\n' ? 3 : 2; continue; }
                    var e = EscapeAt(q)!.Value;
                    sb.Append(e.Ch);
                    q = e.Next;
                    continue;
                }
                sb.Append(ch);
                q++;
            }
            return (sb.ToString(), n, false);
        }
        int SkipWs(int p)
        {
            while (p < n && IsWs(s[p])) p++;
            return p;
        }

        // The address a url() holds: what is written in its place, or null after an error.
        string? CheckUrl(string raw, int at)
        {
            // what a URL parser does first: take off leading and trailing control characters and spaces, drop tabs and line breaks
            var value = raw.Trim(Enumerable.Range(0, 0x21).Select(x => (char)x).ToArray()).Replace("\t", "").Replace("\n", "").Replace("\r", "");
            if (value.StartsWith('#') && FragmentOnly.IsMatch(value)) return value;
            if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                if (DataImage.IsMatch(value)) return value;
                Fail(at, "css_url_external", "A data: address in a stylesheet must be a png, jpeg, gif, webp, avif or svg image.");
                return null;
            }
            if (value == "" || Scheme.IsMatch(value) || value.StartsWith('/') || value.StartsWith('\\') || value.StartsWith('?') || value.StartsWith('#'))
            {
                Fail(at, "css_url_external", "A url() may only name a file of the package (like ../assets/x.svg), a data: image or a #fragment.");
                return null;
            }
            var cut = value.IndexOfAny(['?', '#']);
            if (cut != -1 && value[cut] == '?')
            {
                Fail(at, "css_url_external", "A package address has no query string.");
                return null;
            }
            var pathPart = cut == -1 ? value : value[..cut];
            var fragment = cut == -1 ? "" : value[cut..];
            if (fragment != "" && !FragmentOk.IsMatch(fragment))
            {
                Fail(at, "css_url_external", "A package address may end in a #fragment only.");
                return null;
            }
            var parts = dir == "" ? new List<string>() : dir.Split('/').ToList();
            foreach (var seg in pathPart.Split('/'))
            {
                if (seg is "" or ".") continue;
                if (seg == "..")
                {
                    if (parts.Count == 0)
                    {
                        Fail(at, "css_url_external", "A url() cannot leave the package.");
                        return null;
                    }
                    parts.RemoveAt(parts.Count - 1);
                }
                else parts.Add(seg);
            }
            var full = string.Join('/', parts);
            if (!PackagePath.IsMatch(full) || full.Contains("//"))
            {
                Fail(at, "css_url_external", $"The address \"{pathPart}\" is not a file in assets/ or fonts/ of the package.");
                return null;
            }
            var built = resolve(full);
            if (built == null)
            {
                Fail(at, "css_url_missing", $"The package has no file {full}.");
                return null;
            }
            return built + fragment;
        }
        void WriteUrl(string address) => o.Append("url(").Append(Quote(CssUrl(address))).Append(')');

        // the open brackets: ( (true for an attr( function), [ and {; a stylesheet must close all it opens, and nothing else
        var open = new List<Bracket>();
        var attrDepth = 0;
        // where the top level is: start (between rules), at (inside an at-rule that a ; ends) or rule (inside a prelude, which a ; does not end)
        var stmt = "start";
        (int At, string Message)? imbalance = null;
        void CloseBracket(char c, int at)
        {
            var opener = c switch { ')' => '(', ']' => '[', _ => '{' };
            var top = open.Count > 0 ? open[^1] : null;
            if (top == null || top.C != opener)
            {
                imbalance ??= (at, $"A {c} closes nothing that this stylesheet opened: every {{, [ and ( is closed in the same file.");
                return;
            }
            open.RemoveAt(open.Count - 1);
            if (top.Attr) attrDepth--;
        }

        while (i < n && errors.Count < MaxErrors)
        {
            var ch = s[i];
            if (stmt == "start" && open.Count == 0 && !IsWs(ch) && !(ch == '/' && At(i + 1) == '*')) stmt = ch == '@' ? "at" : "rule";
            if (IsWs(ch))
            {
                var j = i;
                while (j < n && IsWs(s[j])) j++;
                o.Append(s, i, j - i);
                i = j;
            }
            else if (ch == '/' && At(i + 1) == '*')
            {
                var end = s.IndexOf("*/", i + 2, StringComparison.Ordinal);
                if (end == -1) { Fail(i, "css_unterminated_comment", "A comment is never closed."); break; }
                o.Append("/**/");
                i = end + 2;
            }
            else if (ch is '"' or '\'')
            {
                var str = ReadString(i);
                if (!str.Ok) { Fail(i, "css_unterminated_string", "A string is never closed."); i = str.Next; continue; }
                o.Append(Quote(str.Value));
                i = str.Next;
            }
            else if (ch == '@')
            {
                if (StartsIdent(i + 1))
                {
                    var name = ReadName(i + 1);
                    if (Unprefix(name.Value.ToLowerInvariant()) == "import") Fail(i, "css_import", "@import is not allowed: put everything in the package's own stylesheets.");
                    o.Append('@').Append(EscapeIdent(name.Value));
                    i = name.Next;
                }
                else { o.Append('@'); i++; }
            }
            else if (ch == '#')
            {
                var name = ReadName(i + 1);
                o.Append('#').Append(name.Value == "" ? "" : EscapeIdent(name.Value, true));
                i = name.Value == "" ? i + 1 : name.Next;
            }
            else if (StartsIdent(i))
            {
                var name = ReadName(i);
                var lower = name.Value.ToLowerInvariant();
                var bare = Unprefix(lower);
                if (At(name.Next) == '(' && name.Next < n)
                {
                    if (bare == "url")
                    {
                        // url( "..." ) or url(...): both end at the closing parenthesis
                        var p = name.Next + 1;
                        var q = p;
                        while (p < n && IsWs(s[p])) p++;
                        if (At(p) is '"' or '\'' && Has(p))
                        {
                            var str = ReadString(p);
                            var r = SkipTrivia(str.Next);
                            if (!str.Ok) { Fail(i, "css_unterminated_string", "A string is never closed."); i = str.Next; continue; }
                            if (At(r) != ')' || !Has(r))
                            {
                                Fail(i, "css_bad_url", "A url() holds one string and nothing else.");
                                var close = s.IndexOf(')', Math.Min(r, n));
                                i = close == -1 ? n : close + 1;
                                continue;
                            }
                            var built = CheckUrl(str.Value, i);
                            if (built != null) WriteUrl(built);
                            r++;
                            i = r;
                        }
                        else
                        {
                            var value = new StringBuilder();
                            var bad = false;
                            var r = q;
                            var closed = false;
                            while (r < n)
                            {
                                var d = s[r];
                                if (d == ')') { closed = true; r++; break; }
                                if (IsWs(d))
                                {
                                    var after = SkipWs(r);
                                    if (At(after) == ')' && Has(after)) { r = after; continue; }
                                    bad = true;
                                    r = after;
                                    continue;
                                }
                                if (d is '"' or '\'' or '(') { bad = true; r++; continue; }
                                if (d == '\\')
                                {
                                    var e = EscapeAt(r);
                                    if (e == null) { bad = true; r++; continue; }
                                    value.Append(e.Value.Ch);
                                    r = e.Value.Next;
                                    continue;
                                }
                                value.Append(d);
                                r++;
                            }
                            if (!closed || bad) Fail(i, "css_bad_url", "A url() is malformed: write the address in quotes, with nothing else inside the parentheses.");
                            else
                            {
                                var built = CheckUrl(value.ToString(), i);
                                if (built != null) WriteUrl(built);
                            }
                            i = r;
                        }
                        continue;
                    }
                    if (ForbiddenFunctions.Contains(bare)) Fail(i, bare == "expression" ? "css_expression" : "css_forbidden_function", $"{bare}() is not allowed.");
                    open.Add(new Bracket('(', bare == "attr", i));
                    if (bare == "attr") attrDepth++;
                    o.Append(EscapeIdent(name.Value)).Append('(');
                    i = name.Next + 1;
                }
                else
                {
                    if (attrDepth > 0 && bare == "url") Fail(i, "css_forbidden_function", "attr() cannot be used as an address.");
                    if ((ForbiddenProperties.Contains(lower) || ForbiddenProperties.Contains(bare)) && At(SkipTrivia(name.Next)) == ':' && Has(SkipTrivia(name.Next))) Fail(i, "css_behavior", $"{lower} is not allowed.");
                    else if (bare is "progid" or "expression") Fail(i, bare == "expression" ? "css_expression" : "css_behavior", $"{bare} is not allowed.");
                    o.Append(EscapeIdent(name.Value));
                    i = name.Next;
                }
            }
            else if (ch is '(' or '[' or '{')
            {
                open.Add(new Bracket(ch, false, i));
                o.Append(ch);
                i++;
            }
            else if (ch is ')' or ']' or '}')
            {
                CloseBracket(ch, i);
                if (ch == '}' && open.Count == 0) stmt = "start";
                o.Append(ch);
                i++;
            }
            else if (ch == ';')
            {
                if (open.Count == 0 && stmt == "at") stmt = "start";
                o.Append(ch);
                i++;
            }
            else if (IsDigit(ch))
            {
                var j = i;
                while (j < n && (IsDigit(s[j]) || s[j] == '.')) j++;
                o.Append(s, i, j - i);
                i = j;
            }
            else if (ch == '<') { Fail(i, "css_invalid_character", "A < can only be written inside a string."); i++; }
            else if (ch == '\\') { Fail(i, "css_invalid_character", "A backslash that escapes nothing."); i++; }
            else { o.Append(ch); i++; }
        }
        if (errors.Count == 0 && imbalance != null) Fail(imbalance.Value.At, "css_unbalanced", imbalance.Value.Message);
        else if (errors.Count == 0 && open.Count > 0)
        {
            var top = open[^1];
            Fail(top.At, "css_unbalanced", $"A {top.C} is never closed: every {{, [ and ( is closed in the same file, so one stylesheet cannot change the next one.");
        }
        // the top level must be between rules: a prelude left open (an at-rule without its block or ;, a selector, a lone ;) would
        // swallow the first rule of the next stylesheet when the two are put in one <style> (the preview)
        if (errors.Count == 0 && stmt != "start")
            Fail(Math.Max(0, n - 1), "css_unfinished", "A stylesheet ends after a rule ({...}) or an at-rule statement (@layer a;): this one ends inside a selector, an at-rule or a lone ;, which would swallow the first rule of the next stylesheet.");
        return (errors.Count == 0 ? o.ToString() : "", errors);
    }
}
