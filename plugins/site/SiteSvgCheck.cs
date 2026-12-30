using System.Globalization;
using System.Text;

namespace Qodalis.Server.Plugin.Site;

/// <summary>
/// The SVG files of a theme or a block pack (port of the engine's <c>svg-check.ts</c>; <c>vectors/site-theme/svg.json</c>). They are served from the site's own address, so opened on their own they
/// must not run script or load anything: an allow-list read in one pass over the characters (no backtracking). At most 512 KB and 64 levels, an optional XML declaration at the very start (UTF-8
/// only), no other processing instruction, no doctype, no CDATA, only the five predefined references and valid numeric ones, plain element names of <see cref="Elements"/>, attributes of
/// <see cref="Attributes"/> (and <c>data-*</c>, <c>aria-*</c>), <c>href</c> only <c>#id</c>, every <c>url(</c> exactly <c>url(#id)</c>, a few functions, at most 64 <c>use</c> and none chained.
/// Case folding is ASCII only.
/// </summary>
public static class SiteSvgCheck
{
    public const int MaxBytes = 512 * 1024, MaxDepth = 64, MaxUse = 64;
    public const string SvgNs = "http://www.w3.org/2000/svg", XlinkNs = "http://www.w3.org/1999/xlink";

    private static readonly HashSet<string> ValueFunctions = new(StringComparer.Ordinal) { "rgb", "rgba", "hsl", "hsla", "matrix", "translate", "scale", "rotate", "skewx", "skewy" };

    public static readonly HashSet<string> Elements = new(StringComparer.Ordinal)
    {
        "svg", "g", "defs", "symbol", "use", "title", "desc", "marker",
        "path", "rect", "circle", "ellipse", "line", "polyline", "polygon",
        "text", "tspan", "textPath",
        "linearGradient", "radialGradient", "stop", "pattern",
        "clipPath", "mask",
    };

    public static readonly HashSet<string> Attributes = new(StringComparer.Ordinal)
    {
        "id", "class", "lang", "role", "xml:space", "xmlns", "xmlns:xlink", "href", "xlink:href", "version", "viewBox", "preserveAspectRatio",
        "x", "y", "width", "height", "cx", "cy", "r", "rx", "ry", "x1", "y1", "x2", "y2", "fx", "fy", "fr", "points", "d", "pathLength", "transform",
        "dx", "dy", "rotate", "textLength", "lengthAdjust", "startOffset", "method", "spacing",
        "fill", "fill-opacity", "fill-rule", "stroke", "stroke-width", "stroke-linecap", "stroke-linejoin", "stroke-miterlimit", "stroke-dasharray", "stroke-dashoffset", "stroke-opacity",
        "opacity", "color", "display", "visibility", "overflow", "clip-path", "clip-rule", "mask", "marker-start", "marker-mid", "marker-end",
        "font-family", "font-size", "font-style", "font-weight", "font-variant", "font-stretch", "text-anchor", "text-decoration", "letter-spacing", "word-spacing",
        "dominant-baseline", "alignment-baseline", "baseline-shift", "writing-mode", "direction",
        "stop-color", "stop-opacity", "offset", "gradientUnits", "gradientTransform", "spreadMethod",
        "patternUnits", "patternContentUnits", "patternTransform", "clipPathUnits", "maskUnits", "maskContentUnits",
        "markerWidth", "markerHeight", "markerUnits", "refX", "refY", "orient",
        "shape-rendering", "text-rendering", "vector-effect", "mix-blend-mode", "paint-order", "isolation", "focusable",
    };

    private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    private static bool IsDigit(char c) => c is >= '0' and <= '9';
    private static bool IsNameChar(char c) => IsAsciiLetter(c) || IsDigit(c) || c == '_' || c == '-';
    private static bool IsXmlSpace(char c) => c is ' ' or '\t' or '\n' or '\r';

    /// <summary>ASCII-only lower case: <c>A-Z</c> become <c>a-z</c>, everything else stays.</summary>
    public static string AsciiLower(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(c is >= 'A' and <= 'Z' ? (char)(c + 32) : c);
        return sb.ToString();
    }

    /// <summary><c>[A-Za-z_][A-Za-z0-9_.:-]{0,127}</c>, the whole text.</summary>
    internal static bool IsId(string s)
    {
        if (s.Length is < 1 or > 128) return false;
        if (!(IsAsciiLetter(s[0]) || s[0] == '_')) return false;
        for (var i = 1; i < s.Length; i++)
            if (!(IsAsciiLetter(s[i]) || IsDigit(s[i]) || s[i] is '_' or '.' or ':' or '-')) return false;
        return true;
    }

    /// <summary>The text or value with its references decoded, or null with the reason.</summary>
    private static string? Decode(string raw, out string error)
    {
        error = "";
        var sb = new StringBuilder();
        var i = 0;
        while (i < raw.Length)
        {
            var amp = raw.IndexOf('&', i);
            if (amp == -1) { sb.Append(raw, i, raw.Length - i); break; }
            sb.Append(raw, i, amp - i);
            var semi = raw.IndexOf(';', amp + 1);
            if (semi == -1 || semi - amp > 12) { error = "a & that starts no reference (write &amp;)"; return null; }
            var body = raw.Substring(amp + 1, semi - amp - 1);
            if (body.Length > 0 && body[0] == '#')
            {
                var hex = body.Length > 1 && body[1] == 'x';
                var digits = body[(hex ? 2 : 1)..];
                var ok = digits.Length > 0;
                foreach (var c in digits)
                {
                    if (!ok) break;
                    ok = IsDigit(c) || (hex && c is >= 'a' and <= 'f' or >= 'A' and <= 'F');
                }
                long cp = -1;
                if (ok) cp = long.Parse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture);
                var control = cp < 0x20 && cp != 9 && cp != 10 && cp != 13;
                if (!ok || cp == 0 || control || cp > 0x10ffff || (cp >= 0xd800 && cp <= 0xdfff) || cp == 0xfffe || cp == 0xffff)
                {
                    error = $"the reference &{Cut(body, 10)}; is not a character an SVG can hold";
                    return null;
                }
                sb.Append(char.ConvertFromUtf32((int)cp));
            }
            else
            {
                var ch = body switch { "amp" => "&", "lt" => "<", "gt" => ">", "quot" => "\"", "apos" => "'", _ => null };
                if (ch == null) { error = $"the entity &{Cut(body, 10)}; is not one of the five predefined (an SVG declares no entities)"; return null; }
                sb.Append(ch);
            }
            i = semi + 1;
        }
        return sb.ToString();
    }

    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>Why an SVG file cannot be used, or null.</summary>
    public static string? Problem(string text)
    {
        if (text.Length > MaxBytes || Encoding.UTF8.GetByteCount(text) > MaxBytes) return $"an SVG is at most {MaxBytes / 1024} KB";
        var s = text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        var n = s.Length;
        var i = 0;
        char At(int k) => k < n ? s[k] : '\0';
        // the XML declaration, only at the very start
        if (s.StartsWith("<?xml", StringComparison.Ordinal) && (IsXmlSpace(At(5)) || At(5) == '?'))
        {
            var end = s.IndexOf("?>", 5, StringComparison.Ordinal);
            if (end == -1 || s[5..end].Contains('<')) return "the XML declaration is not closed";
            var declaration = AsciiLower(s[5..end]);
            var at = declaration.IndexOf("encoding", StringComparison.Ordinal);
            if (at != -1)
            {
                var m = System.Text.RegularExpressions.Regex.Match(declaration[at..], "^encoding\\s*=\\s*([\"'])([^\"']*)\\1");
                if (!m.Success || m.Groups[2].Value != "utf-8") return "the XML declaration may only name the encoding UTF-8 (the checks read the file as UTF-8)";
            }
            i = end + 2;
        }
        var stack = new List<string>();
        // the id of each open element (null: none), and the <use> elements with the ids of the elements around them
        var ids = new List<string?>();
        var useRefs = new List<(string? Target, List<string> Ancestors)>();
        var uses = 0;
        var root = false;
        var rootClosed = false;
        while (i < n)
        {
            var lt = s.IndexOf('<', i);
            var textEnd = lt == -1 ? n : lt;
            if (textEnd > i)
            {
                var chunk = s[i..textEnd];
                if (Decode(chunk, out var err) == null) return $"text with {err}";
                if (stack.Count == 0 && chunk.Any(c => !IsXmlSpace(c))) return "text outside the <svg> element";
            }
            if (lt == -1) break;
            i = lt;
            var next = At(i + 1);
            if (next == '!')
            {
                if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
                {
                    var end = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    if (end == -1) return "a comment is never closed";
                    i = end + 3;
                    continue;
                }
                return string.CompareOrdinal(s, i, "<![CDATA[", 0, 9) == 0 ? "an SVG cannot hold CDATA" : "an SVG cannot hold a doctype or any declaration (no entities)";
            }
            if (next == '?') return "an SVG cannot hold a processing instruction (only the XML declaration at the very start)";
            if (next == '/')
            {
                var j2 = i + 2;
                while (j2 < n && IsNameChar(s[j2])) j2++;
                var endName = s[(i + 2)..j2];
                while (j2 < n && IsXmlSpace(s[j2])) j2++;
                if (At(j2) != '>') return "an end tag is malformed";
                if (stack.Count == 0 || stack[^1] != endName) return $"</{Cut(endName, 30)}> closes nothing";
                stack.RemoveAt(stack.Count - 1);
                ids.RemoveAt(ids.Count - 1);
                if (stack.Count == 0) rootClosed = true;
                i = j2 + 1;
                continue;
            }
            // a start tag
            if (!IsAsciiLetter(next)) return "a < that starts no element";
            if (rootClosed) return "content after the <svg> element";
            var j = i + 1;
            while (j < n && IsNameChar(s[j])) j++;
            var name = s[(i + 1)..j];
            if (At(j) == ':') return $"the element <{Cut(name, 20)}:...> has a namespace prefix: an SVG file uses plain element names";
            if (!Elements.Contains(name)) return $"the element <{Cut(name, 30)}> is not allowed in an SVG (shapes, gradients, patterns, clip and mask, text, title and desc only)";
            if (!root && name != "svg") return "the root element must be <svg>";
            var isRoot = !root;
            root = true;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? ownId = null, useTarget = null;
            var selfClosing = false;
            var rootNs = false;
            for (; ; )
            {
                while (j < n && IsXmlSpace(s[j])) j++;
                if (j >= n) return "a tag is never closed";
                var c = s[j];
                if (c == '>') { j++; break; }
                if (c == '/')
                {
                    if (At(j + 1) != '>') return "a / in a tag that does not end it";
                    selfClosing = true;
                    j += 2;
                    break;
                }
                // an attribute
                var nameStart = j;
                if (!(IsAsciiLetter(c) || c == '_')) return "an attribute name is malformed";
                while (j < n && (IsNameChar(s[j]) || s[j] == ':')) j++;
                var attr = s[nameStart..j];
                var lower = AsciiLower(attr);
                if (lower.StartsWith("on", StringComparison.Ordinal)) return $"the attribute {Cut(attr, 30)} is an event handler";
                if (lower == "style") return "an SVG cannot hold style attributes: use presentation attributes (fill, stroke, ...)";
                if (attr.Contains(':') && attr != "xlink:href" && attr != "xml:space" && attr != "xmlns:xlink") return $"the attribute {Cut(attr, 30)} has a namespace prefix: only xlink:href and xml:space are allowed";
                var known = Attributes.Contains(attr) || IsDataName(attr) || IsAriaName(attr);
                if (!known) return $"the attribute {Cut(attr, 30)} is not allowed in an SVG (presentation and geometry attributes only)";
                if (!seen.Add(attr)) return $"the attribute {attr} is written twice";
                while (j < n && IsXmlSpace(s[j])) j++;
                if (At(j) != '=') return $"the attribute {attr} has no value";
                j++;
                while (j < n && IsXmlSpace(s[j])) j++;
                var q = At(j);
                if (q != '"' && q != '\'') return $"the value of {attr} is not in quotes";
                var close = s.IndexOf(q, j + 1);
                if (close == -1) return $"the value of {attr} is never closed";
                var rawValue = s.Substring(j + 1, close - j - 1);
                j = close + 1;
                if (rawValue.Contains('<')) return $"the value of {attr} holds a <";
                var value = Decode(rawValue, out var verr);
                if (value == null) return $"the value of {attr} has {verr}";
                if (value.Contains('\\')) return $"the value of {attr} holds a backslash";
                if (attr == "xmlns")
                {
                    if (value != SvgNs) return "xmlns must be http://www.w3.org/2000/svg";
                    rootNs = true;
                }
                else if (attr == "xmlns:xlink")
                {
                    if (value != XlinkNs) return "xmlns:xlink must be http://www.w3.org/1999/xlink";
                }
                else if (attr is "href" or "xlink:href")
                {
                    if (value.Length < 2 || value[0] != '#' || !IsId(value[1..])) return $"{attr} may only point to an element of the same file (#id)";
                }
                if (AsciiLower(value).Contains("url(", StringComparison.Ordinal))
                {
                    if (!(value.StartsWith("url(#", StringComparison.Ordinal) && value.EndsWith(')') && value.Length >= 6 && IsId(value[5..^1]))) return $"the value of {attr} holds a url( that is not url(#id)";
                }
                else if (value.Contains('('))
                {
                    var bad = FunctionProblem(value);
                    if (bad != null) return $"the value of {attr} {bad}";
                }
                if (attr == "id") ownId = value;
                else if (attr is "href" or "xlink:href" && name == "use") useTarget = value[1..];
            }
            if (isRoot && !rootNs) return "the <svg> element needs xmlns=\"http://www.w3.org/2000/svg\"";
            if (name == "use")
            {
                if (++uses > MaxUse) return $"an SVG has at most {MaxUse} <use> elements";
                useRefs.Add((useTarget, ids.Where(x => x != null).Select(x => x!).ToList()));
            }
            if (!selfClosing)
            {
                if (stack.Count >= MaxDepth) return $"elements nest at most {MaxDepth} levels";
                stack.Add(name);
                ids.Add(ownId);
            }
            else if (stack.Count == 0) rootClosed = true;
            i = j;
        }
        if (!root) return "the file is not an SVG image";
        if (stack.Count > 0) return $"<{stack[^1]}> is never closed";
        // a <use> inside an element that another <use> draws would multiply: refused
        var targets = new HashSet<string>(useRefs.Where(u => u.Target != null).Select(u => u.Target!), StringComparer.Ordinal);
        if (useRefs.Any(u => u.Ancestors.Any(targets.Contains))) return "a <use> sits inside an element that another <use> points to (<use> cannot be chained)";
        return null;
    }

    /// <summary><c>data-[a-z0-9-]{1,40}</c>, the whole name.</summary>
    private static bool IsDataName(string a) => a.StartsWith("data-", StringComparison.Ordinal) && a.Length is >= 6 and <= 45 && a[5..].All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-');
    /// <summary><c>aria-[a-z]{1,30}</c>, the whole name.</summary>
    private static bool IsAriaName(string a) => a.StartsWith("aria-", StringComparison.Ordinal) && a.Length is >= 6 and <= 35 && a[5..].All(c => c is >= 'a' and <= 'z');

    /// <summary>Why the functions of a value are not allowed (it holds a <c>(</c>), or null.</summary>
    private static string? FunctionProblem(string value)
    {
        if (value.Contains('"') || value.Contains('\'')) return "holds a function and a quote";
        for (var k = value.IndexOf('('); k != -1; k = value.IndexOf('(', k + 1))
        {
            var a = k;
            while (a > 0 && (IsAsciiLetter(value[a - 1]) || IsDigit(value[a - 1]) || value[a - 1] is '-' or '_')) a--;
            var fn = AsciiLower(value[a..k]);
            if (!ValueFunctions.Contains(fn)) return $"calls {(fn == "" ? "a parenthesis" : fn + "(")} (only url(#id), rgb, rgba, hsl, hsla, matrix, translate, scale, rotate, skewX and skewY are allowed)";
        }
        return null;
    }
}
