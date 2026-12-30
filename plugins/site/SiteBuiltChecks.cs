using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>The result of a built-page scan: <see cref="Code"/> is <c>script_not_allowed</c>, <c>markup_not_allowed</c> or <c>invalid_script_address</c>; <see cref="Scripts"/> are the allowed scripts the page links, in the order of the page.</summary>
public sealed record SiteScriptCheck(bool Ok, string? Code, string? Message, IReadOnlyList<string> Scripts);

/// <summary>What the site itself plans for one page: the exact <c>&lt;script&gt;</c> tags of its own list and of the engine's files per placement, and the paths its forms post to.</summary>
public sealed record SiteBuiltPlan(IReadOnlyList<string> Head, IReadOnlyList<string> BodyEnd, IReadOnlyList<string>? Forms = null)
{
    public static SiteBuiltPlan None { get; } = new([], [], []);
}

/// <summary>
/// What a built page may hold that runs or loads code (port of the engine's <c>script-forms.ts</c>, whose header is its specification; <c>vectors/site-theme/script-forms.json</c> and
/// <c>block-markup.json</c>): one left-to-right pass over the characters, ASCII case folding, nothing skipped on purpose (comments, raw text, CDATA and <c>&lt;svg&gt;</c> are scanned like any other
/// text). <see cref="CheckBuiltScripts"/> checks a page; <see cref="CheckBlockMarkup"/> re-reads the output of one own block with the tree rules of the HTML parser.
/// </summary>
public static class SiteBuiltChecks
{
    private static readonly Regex Address = new(@"^(?:/[a-z0-9][a-z0-9-]{0,62}){0,3}/assets/(?:theme|pack\.[a-z][a-z0-9-]{1,39})\.[0-9a-f]{16,64}\.js$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> RefusedElements = new(StringComparer.Ordinal)
    {
        "base", "frame", "frameset", "object", "embed", "applet", "portal", "fencedframe", "xmp", "noembed", "noframes", "noscript", "plaintext", "handler",
        "set", "animate", "animatemotion", "animatetransform", "discard",
    };
    private static readonly HashSet<string> UrlAttributes = new(StringComparer.Ordinal)
    {
        "href", "src", "srcset", "action", "formaction", "poster", "data", "cite", "background", "longdesc", "ping", "manifest", "codebase", "usemap", "icon", "dynsrc", "lowsrc", "xlink:href",
        "attributionsrc", "imagesrcset", "profile", "archive", "classid",
    };
    private static readonly HashSet<string> RequestAttributes = new(StringComparer.Ordinal) { "attributionsrc", "ping", "imagesrcset" };
    private static readonly HashSet<string> FormOverrides = new(StringComparer.Ordinal) { "formaction", "formenctype", "formmethod", "formtarget", "formnovalidate" };
    private static readonly HashSet<string> ReferrerPolicies = new(StringComparer.Ordinal) { "no-referrer", "same-origin", "strict-origin", "strict-origin-when-cross-origin" };
    private static readonly Regex Embed = new(@"^https://(?:www\.youtube-nocookie\.com/embed/[A-Za-z0-9_-]{11}|player\.vimeo\.com/video/[0-9]{1,12})$", RegexOptions.CultureInvariant);
    private static readonly Regex FormActionText = new(@"^/(?![/\\])[^\s\u0000-\u001f\u007f\\]*$", RegexOptions.CultureInvariant);
    private static readonly Regex BadAmpersand = new(@"&(?!(?:amp|lt|gt|quot|apos|#39);)", RegexOptions.CultureInvariant);
    private static readonly Regex BasicRef = new(@"&(amp|lt|gt|quot|apos|#39);", RegexOptions.CultureInvariant);

    private static bool IsLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    private static bool IsDigit(char c) => c is >= '0' and <= '9';
    private static bool IsWs(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';
    private static string Lower(string s) => SiteSvgCheck.AsciiLower(s);
    private static string Cut(string s, int n) => s.Length <= n ? s : s[..n];

    private sealed class Refusal(string code, string message) : Exception(message)
    {
        public string Code { get; } = code;
    }

    private sealed record Attribute(string Name, string? Value);
    private sealed record StartTag(string Name, List<Attribute> Attributes, bool Slash, int End);

    /// <summary>Reads the start tag at <paramref name="i"/> (a <c>&lt;</c> and a letter). Throws a Refusal for what cannot be read.</summary>
    private static StartTag ReadStartTag(string html, int i)
    {
        var n = html.Length;
        char At(int k) => k < n ? html[k] : '\0';
        var j = i + 1;
        while (j < n && !IsWs(html[j]) && html[j] != '/' && html[j] != '>') j++;
        var name = Lower(html[(i + 1)..j]);
        var attributes = new List<Attribute>();
        var slash = false;
        for (; ; )
        {
            while (j < n && IsWs(html[j])) j++;
            if (j >= n) throw new Refusal("markup_not_allowed", $"The tag <{Cut(name, 30)} is never closed.");
            var c = html[j];
            if (c == '>') return new StartTag(name, attributes, slash, j + 1);
            if (c == '/') { slash = true; j++; continue; }
            var start = j;
            if (!(IsLetter(c) || c == '_' || c == ':')) throw new Refusal("markup_not_allowed", $"An attribute of <{Cut(name, 30)}> has a name that is not plain.");
            j++;
            while (j < n && (IsLetter(html[j]) || IsDigit(html[j]) || html[j] is '_' or ':' or '.' or '-')) j++;
            if (j < n && !IsWs(html[j]) && html[j] != '/' && html[j] != '>' && html[j] != '=') throw new Refusal("markup_not_allowed", $"An attribute of <{Cut(name, 30)}> has a name that is not plain.");
            var attr = Lower(html[start..j]);
            var k = j;
            while (k < n && IsWs(html[k])) k++;
            if (At(k) != '=' || k >= n) { attributes.Add(new Attribute(attr, null)); continue; }
            k++;
            while (k < n && IsWs(html[k])) k++;
            var q = At(k);
            string value;
            if ((q == '"' || q == '\'') && k < n)
            {
                var close = html.IndexOf(q, k + 1);
                if (close == -1) throw new Refusal("markup_not_allowed", $"The tag <{Cut(name, 30)} is never closed.");
                value = html[(k + 1)..close];
                j = close + 1;
            }
            else
            {
                var m = k;
                while (m < n && !IsWs(html[m]) && html[m] != '>')
                {
                    if (html[m] is '"' or '\'' or '=' or '`') throw new Refusal("markup_not_allowed", $"An attribute value of <{Cut(name, 30)} has a quote or = in it and is not quoted.");
                    m++;
                }
                if (m == k) throw new Refusal("markup_not_allowed", $"An attribute of <{Cut(name, 30)} has no value after the =.");
                value = html[k..m];
                j = m;
            }
            if (value.Contains('<')) throw new Refusal("markup_not_allowed", $"An attribute value of <{Cut(name, 30)} holds a < (the engine writes &lt;).");
            attributes.Add(new Attribute(attr, value));
        }
    }

    /// <summary>The value of a URL attribute as a browser sees the address: references decoded, characters up to U+0020 and U+007F removed, lower case.</summary>
    private static string AddressOf(string value)
    {
        var o = new StringBuilder();
        var i = 0;
        var n = value.Length;
        char At(int k) => k < n ? value[k] : '\0';
        while (i < n)
        {
            var c = value[i];
            if (c != '&') { o.Append(c); i++; continue; }
            var next = At(i + 1);
            if (next == '#')
            {
                var hex = At(i + 2) is 'x' or 'X';
                var j = i + (hex ? 3 : 2);
                var from = j;
                while (j < n && (IsDigit(value[j]) || (hex && value[j] is >= 'a' and <= 'f' or >= 'A' and <= 'F'))) j++;
                if (j == from) { o.Append('&'); i++; continue; }
                var digits = value[from..j];
                // a very long number is above U+10FFFF whatever it is
                var cp = digits.Length > 8 ? long.MaxValue : Convert.ToInt64(digits, hex ? 16 : 10);
                if (cp == 0 || cp > 0x10ffff || (cp >= 0xd800 && cp <= 0xdfff)) o.Append('\uFFFD'); else o.Append(char.ConvertFromUtf32((int)cp));
                i = At(j) == ';' ? j + 1 : j;
            }
            else if (IsLetter(next))
            {
                var j = i + 1;
                while (j < n && (IsLetter(value[j]) || IsDigit(value[j]))) j++;
                var name = value[(i + 1)..j];
                var named = name switch { "amp" => "&", "lt" => "<", "gt" => ">", "quot" => "\"", "apos" => "'", _ => null };
                if (At(j) == ';' && named != null) { o.Append(named); i = j + 1; }
                else throw new Refusal("script_not_allowed", $"An address holds the character reference &{Cut(name, 20)}, which the check cannot read: write it plainly.");
            }
            else { o.Append('&'); i++; }
        }
        var plain = new StringBuilder();
        foreach (var ch in o.ToString()) if (ch > 0x20 && ch != 0x7f) plain.Append(ch);
        return Lower(plain.ToString());
    }

    private static void CheckAddress(string value, string tag, string attr)
    {
        var a = AddressOf(value);
        var picture = (tag is "img" or "source") && attr is "src" or "srcset";
        if (a.StartsWith("javascript:", StringComparison.Ordinal) || a.StartsWith("vbscript:", StringComparison.Ordinal) || (a.StartsWith("data:", StringComparison.Ordinal) && !(picture && a.StartsWith("data:image/", StringComparison.Ordinal))))
            throw new Refusal("script_not_allowed", "An address runs script or is a page of its own (javascript:, vbscript:, data:).");
    }

    /// <summary>A value as the engine wrote it: the five basic references decoded.</summary>
    private static string DecodeBasic(string v) => BasicRef.Replace(v, m => m.Groups[1].Value switch { "amp" => "&", "lt" => "<", "gt" => ">", "quot" => "\"", _ => "'" });

    private static bool FormActionOk(string v) => !BadAmpersand.IsMatch(v) && FormActionText.IsMatch(DecodeBasic(v));

    private static string? Get(StartTag tag, string name) => tag.Attributes.FirstOrDefault(a => a.Name == name)?.Value;

    private static void CheckTag(StartTag tag, ISet<string>? formTargets)
    {
        if (tag.Name == "iframe")
        {
            var src = Get(tag, "src");
            if (src == null || !Embed.IsMatch(src)) throw new Refusal("markup_not_allowed", "An <iframe> is only allowed for the embed of a YouTube or Vimeo video (the video block).");
        }
        if (RefusedElements.Contains(tag.Name)) throw new Refusal("markup_not_allowed", $"The element <{tag.Name}> is not allowed in a built page.");
        foreach (var a in tag.Attributes)
        {
            if (a.Name.StartsWith("on", StringComparison.Ordinal)) throw new Refusal("script_not_allowed", $"The attribute {a.Name} is an event handler.");
            if (a.Name == "srcdoc") throw new Refusal("markup_not_allowed", "The attribute srcdoc is not allowed.");
            if (RequestAttributes.Contains(a.Name)) throw new Refusal("markup_not_allowed", $"The attribute {a.Name} makes the browser send a request to any address and is not allowed.");
            if (a.Name == "referrerpolicy" && !ReferrerPolicies.Contains(Lower(a.Value ?? "")))
                throw new Refusal("markup_not_allowed", "referrerpolicy may only narrow what the browser sends (no-referrer, same-origin, strict-origin, strict-origin-when-cross-origin).");
            if (a.Name == "crossorigin" && a.Value != null && a.Value != "" && Lower(a.Value) != "anonymous") throw new Refusal("markup_not_allowed", "crossorigin may only be empty or anonymous.");
            if (UrlAttributes.Contains(a.Name) && a.Value != null)
            {
                if (a.Name == "srcset")
                {
                    var part = new StringBuilder();
                    foreach (var ch in a.Value + ",")
                    {
                        if (ch == ',' || IsWs(ch))
                        {
                            if (part.Length > 0) { CheckAddress(part.ToString(), tag.Name, a.Name); part.Clear(); }
                        }
                        else part.Append(ch);
                    }
                }
                else CheckAddress(a.Value, tag.Name, a.Name);
            }
        }
        foreach (var a in tag.Attributes)
            if (FormOverrides.Contains(a.Name)) throw new Refusal("markup_not_allowed", $"The attribute {a.Name} changes where or how a form posts and is not allowed in a built page.");
        if (tag.Name == "form")
        {
            foreach (var a in tag.Attributes)
                if (a.Name is "enctype" or "target") throw new Refusal("markup_not_allowed", $"The attribute {a.Name} of a <form> is not allowed in a built page.");
            var action = Get(tag, "action");
            if (action == null || !FormActionOk(action) || Get(tag, "method") != "post")
                throw new Refusal("markup_not_allowed", "A <form> must have method=\"post\" and an action that is a path of this server (one leading /, no backslash, no white space).");
            if (formTargets != null && !formTargets.Contains(DecodeBasic(action))) throw new Refusal("markup_not_allowed", "A <form> may only post to a form or an action of this site.");
        }
        if (tag.Name == "meta" && tag.Attributes.Any(a => a.Name == "http-equiv")) throw new Refusal("markup_not_allowed", "<meta http-equiv> is not allowed in a built page.");
        if (tag.Name == "link")
        {
            var rel = Regex.Split(Lower(Get(tag, "rel") ?? ""), "[ \t\n\f\r]+");
            if (rel.Contains("import") || rel.Contains("modulepreload") || (rel.Contains("preload") && Lower(Get(tag, "as") ?? "") == "script"))
                throw new Refusal("markup_not_allowed", "A <link> that loads a script or an import is not allowed in a built page.");
        }
    }

    private static Dictionary<string, int> Counts(IEnumerable<string> list)
    {
        var m = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in list) m[t] = m.GetValueOrDefault(t) + 1;
        return m;
    }

    /// <summary>The address a planned site-script tag loads: its <c>data-src</c> (the consent form) or its <c>src</c>.</summary>
    private static string PlannedAddress(StartTag tag) =>
        DecodeBasic((tag.Attributes.FirstOrDefault(x => x.Name == "data-src") ?? tag.Attributes.FirstOrDefault(x => x.Name == "src"))?.Value ?? "");

    /// <summary>The index of the first <c>&lt;/head</c> followed by white space, <c>/</c> or <c>&gt;</c> (any ASCII case), or -1.</summary>
    private static int HeadEnd(string html)
    {
        var i = html.IndexOf("</", StringComparison.Ordinal);
        while (i != -1)
        {
            var word = html.Length >= i + 6 ? html.Substring(i + 2, 4) : html[Math.Min(html.Length, i + 2)..Math.Min(html.Length, i + 6)];
            if (Lower(word) == "head" && (i + 6 >= html.Length || IsWs(html[i + 6]) || html[i + 6] == '/' || html[i + 6] == '>')) return i;
            i = html.IndexOf("</", i + 2, StringComparison.Ordinal);
        }
        return -1;
    }

    /// <summary>
    /// Checks a built page. <paramref name="allowed"/>: the addresses of the scripts of the version (<c>/site/assets/theme.0123456789abcdef0123.js</c>). <paramref name="plan"/>: what the site plans for this page;
    /// without it the page may hold no script of the site's own list and no form.
    /// </summary>
    public static SiteScriptCheck CheckBuiltScripts(string html, IEnumerable<string> allowed, SiteBuiltPlan? plan = null) => Scan(html, allowed, true, plan ?? SiteBuiltPlan.None);

    /// <summary>The same scan; <paramref name="strictAddresses"/> false lets the allowed addresses be any; a null <paramref name="plan"/> (a block, not a page) checks no form target and allows no site script.</summary>
    public static SiteScriptCheck Scan(string html, IEnumerable<string> allowed, bool strictAddresses, SiteBuiltPlan? plan)
    {
        var addresses = new HashSet<string>(allowed, StringComparer.Ordinal);
        foreach (var a in addresses)
            if (strictAddresses && !Address.IsMatch(a)) return new SiteScriptCheck(false, "invalid_script_address", $"{a} is not the address of a theme or pack script.", []);
        var planned = plan ?? SiteBuiltPlan.None;
        ISet<string>? formTargets = plan == null ? null : new HashSet<string>(planned.Forms ?? [], StringComparer.Ordinal);
        var inHead = Counts(planned.Head);
        var inBody = Counts(planned.BodyEnd);
        var headEndAt = planned.Head.Count + planned.BodyEnd.Count > 0 ? HeadEnd(html) : -1;
        var scripts = new List<string>();
        char At(int k) => k < html.Length ? html[k] : '\0';
        try
        {
            var i = html.IndexOf('<');
            while (i != -1)
            {
                var c = At(i + 1);
                if (IsLetter(c))
                {
                    var tag = ReadStartTag(html, i);
                    CheckTag(tag, formTargets);
                    var took = false;
                    if (tag.Name == "script")
                    {
                        // a tag of the site's own list: byte for byte one of the plan, once, in its placement
                        var raw = html[i..Math.Min(html.Length, tag.End + 9)];
                        var list = headEndAt != -1 && i < headEndAt ? inHead : inBody;
                        var left = list.GetValueOrDefault(raw);
                        if (left > 0 && (ReferenceEquals(list, inBody) ? i > headEndAt : true))
                        {
                            list[raw] = left - 1;
                            scripts.Add(PlannedAddress(tag));
                            took = true;
                        }
                    }
                    if (took) i = IndexOfLt(html, tag.End + 9);
                    else if (tag.Name == "script")
                    {
                        var src = tag.Attributes.Where(a => a.Name == "src").ToList();
                        var defer = tag.Attributes.Where(a => a.Name == "defer").ToList();
                        var ok = !tag.Slash && src.Count == 1 && src[0].Value != null && addresses.Contains(src[0].Value!) && defer.Count == 1 && (defer[0].Value == null || defer[0].Value == "")
                            && tag.Attributes.Count == src.Count + defer.Count && Lower(html[Math.Min(html.Length, tag.End)..Math.Min(html.Length, tag.End + 9)]) == "</script>";
                        if (!ok) throw new Refusal("script_not_allowed", "The page holds a script that is not a linked script of its theme or plugins, or a tag of the site's own scripts exactly as the engine writes it for this page.");
                        scripts.Add(src[0].Value!);
                        i = IndexOfLt(html, tag.End + 9);
                    }
                    else i = IndexOfLt(html, tag.End);
                }
                else if (c == '/' && IsLetter(At(i + 2)))
                {
                    var j = i + 2;
                    while (j < html.Length && !IsWs(html[j]) && html[j] != '/' && html[j] != '>') j++;
                    if (Lower(html[(i + 2)..j]) == "script") throw new Refusal("script_not_allowed", "The page holds a script that is not a linked script of its theme or plugins.");
                    i = IndexOfLt(html, i + 2);
                }
                else i = IndexOfLt(html, i + 1);
            }
        }
        catch (Refusal e)
        {
            return new SiteScriptCheck(false, e.Code, e.Message, scripts);
        }
        return new SiteScriptCheck(true, null, null, scripts);
    }

    private static int IndexOfLt(string html, int from) => from >= html.Length ? -1 : html.IndexOf('<', from);

    private static readonly HashSet<string> Void = new(StringComparer.Ordinal) { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr" };
    private static readonly HashSet<string> OptionalEnd = new(StringComparer.Ordinal) { "p", "li", "dt", "dd", "tr", "td", "th", "thead", "tbody", "tfoot", "option", "optgroup", "colgroup", "caption", "rt", "rp" };
    private static readonly HashSet<string> TextElements = new(StringComparer.Ordinal) { "textarea", "title" };
    private static readonly Regex Marker = new(@"^<!--/?qs:", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> Formatting = new(StringComparer.Ordinal) { "a", "b", "big", "code", "em", "font", "i", "nobr", "s", "small", "strike", "strong", "tt", "u" };
    private static readonly HashSet<string> ClosesP = new(StringComparer.Ordinal)
    {
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div", "dl", "fieldset", "figcaption", "figure", "footer", "header", "hgroup", "main", "menu", "nav", "ol",
        "p", "search", "section", "summary", "ul", "h1", "h2", "h3", "h4", "h5", "h6", "pre", "listing", "form", "plaintext", "table", "xmp", "hr", "li", "dd", "dt",
    };
    private static readonly HashSet<string> ScopeBoundary = new(StringComparer.Ordinal) { "applet", "caption", "html", "table", "td", "th", "marquee", "object", "template", "button" };
    private static readonly HashSet<string> Special = new(StringComparer.Ordinal)
    {
        "address", "applet", "area", "article", "aside", "base", "basefont", "bgsound", "blockquote", "body", "br", "button", "caption", "center", "col", "colgroup", "dd", "details", "dir", "div", "dl", "dt",
        "embed", "fieldset", "figcaption", "figure", "footer", "form", "frame", "frameset", "h1", "h2", "h3", "h4", "h5", "h6", "head", "header", "hgroup", "hr", "html", "iframe", "img", "input", "keygen",
        "li", "link", "listing", "main", "marquee", "menu", "meta", "nav", "noembed", "noframes", "noscript", "object", "ol", "p", "param", "plaintext", "pre", "script", "search", "section", "select",
        "source", "style", "summary", "table", "tbody", "td", "template", "textarea", "tfoot", "th", "thead", "title", "tr", "track", "ul", "wbr", "xmp",
    };
    private static readonly Dictionary<string, string[]> TableContext = new(StringComparer.Ordinal)
    {
        ["table"] = ["caption", "colgroup", "thead", "tbody", "tfoot"], ["thead"] = ["tr"], ["tbody"] = ["tr"], ["tfoot"] = ["tr"], ["tr"] = ["td", "th"], ["colgroup"] = ["col"],
    };
    private static readonly Dictionary<string, string[]> NeedsParent = new(StringComparer.Ordinal)
    {
        ["caption"] = ["table"], ["colgroup"] = ["table"], ["thead"] = ["table"], ["tbody"] = ["table"], ["tfoot"] = ["table"], ["tr"] = ["thead", "tbody", "tfoot"], ["td"] = ["tr"], ["th"] = ["tr"],
        ["col"] = ["colgroup"], ["optgroup"] = ["select"], ["option"] = ["select", "optgroup", "datalist"],
    };
    private static readonly HashSet<string> ParserSpecial = new(StringComparer.Ordinal) { "html", "head", "body", "frame", "frameset", "image", "isindex", "keygen", "math", "noscript", "template", "plaintext", "xmp", "noembed", "noframes", "style", "rb", "rtc" };
    private static readonly HashSet<string> Breakout = new(StringComparer.Ordinal)
    {
        "b", "big", "blockquote", "body", "br", "center", "code", "dd", "div", "dl", "dt", "em", "embed", "h1", "h2", "h3", "h4", "h5", "h6", "head", "hr", "i", "img", "li", "listing", "menu", "meta", "nobr",
        "ol", "p", "pre", "ruby", "s", "small", "span", "strong", "strike", "sub", "sup", "table", "tt", "u", "ul", "var", "font",
    };
    private static readonly HashSet<string> IntegrationPoints = new(StringComparer.Ordinal) { "foreignobject", "desc", "title" };
    private static readonly Regex Heading = new("^h[1-6]$", RegexOptions.CultureInvariant);

    /// <summary>The problem with a start tag at this place of the stack (the HTML parser would close, move, ignore or rename something), or null.</summary>
    private static string? ParserProblem(string name, List<string> stack, int svgOpen)
    {
        if (svgOpen > 0)
            return Breakout.Contains(name) || IntegrationPoints.Contains(name) ? $"<{name}> inside <svg> leaves the svg for a browser" : null;
        var top = stack.Count > 0 ? stack[^1] : "";
        if (ParserSpecial.Contains(name)) return $"<{name}> is rewritten or dropped by the HTML parser";
        if (TableContext.TryGetValue(top, out var allowed) && !allowed.Contains(name)) return $"<{name}> inside <{top}> is moved out of the table by the HTML parser";
        if (NeedsParent.TryGetValue(name, out var needs) && !needs.Contains(top))
            return $"<{name}> needs {string.Join(" or ", needs.Select(x => $"<{x}>"))} as its parent, not <{(top == "" ? "div" : top)}>: the HTML parser would drop or move it";
        if (top is "select" or "optgroup")
        {
            if (name != "option" && !(name == "optgroup" && top == "select")) return $"<{name}> inside <{top}> is dropped by the HTML parser";
        }
        else if (top == "option" && name != "option") return $"<{name}> inside <option> is dropped by the HTML parser";
        if (ClosesP.Contains(name))
            for (var s = stack.Count - 1; s >= 0; s--)
            {
                if (stack[s] == "p") return $"<{name}> closes the <p> it is in (the HTML parser ends a paragraph there)";
                if (ScopeBoundary.Contains(stack[s])) break;
            }
        if (name is "li" or "dd" or "dt")
            for (var s = stack.Count - 1; s >= 0; s--)
            {
                var e = stack[s];
                if (name == "li" ? e == "li" : e is "dd" or "dt") return $"<{name}> closes the open <{e}> the HTML parser finds above it, through any <div>";
                if (Special.Contains(e) && e is not ("address" or "div" or "p")) break;
            }
        if (name is "button" or "a" or "form" or "nobr" && stack.Contains(name)) return $"<{name}> inside <{name}>: the HTML parser closes the first one";
        if (Heading.IsMatch(name) && Heading.IsMatch(top)) return $"<{name}> inside <{top}>: the HTML parser closes the first heading";
        return null;
    }

    /// <summary>
    /// The output of one own block, <c>&lt;div ...&gt;...&lt;/div&gt;</c>, re-read with the tokenizer of <see cref="CheckBuiltScripts"/> and the tree rules of the HTML parser (implied end tags, foster
    /// parenting, nesting of <c>a</c>/<c>button</c>/<c>form</c>/headings, the table and select modes, foreign content of <c>&lt;svg&gt;</c>): it must be one balanced element (the wrapper, closed once, at the very
    /// end) that a browser builds as it is written, with no comment but the engine's <c>&lt;!--qs:...--&gt;</c> markers. Returns the problem, or null.
    /// </summary>
    public static string? CheckBlockMarkup(string html)
    {
        var stack = new List<string>();
        var svgOpen = 0;
        var i = html.IndexOf('<');
        var first = true;
        var pos = 0;
        char At(int k) => k < html.Length ? html[k] : '\0';
        List<string> Pop(int at)
        {
            var removed = stack.GetRange(at, stack.Count - at);
            stack.RemoveRange(at, stack.Count - at);
            svgOpen -= removed.Count(x => x == "svg");
            return removed;
        }
        try
        {
            while (i != -1)
            {
                if (stack.Count > 0 && TableContext.ContainsKey(stack[^1]) && (pos <= i ? html[pos..i] : "").Any(ch => !IsWs(ch)))
                    return $"text inside <{stack[^1]}> is moved out of the table by the HTML parser";
                var c = At(i + 1);
                if (first && !(c == 'd' && string.CompareOrdinal(html, i, "<div", 0, 4) == 0 && (char.IsWhiteSpace(At(i + 4)) || At(i + 4) is '>' or '/' or '\uFEFF')))
                    return "the output does not start with the wrapper <div>";
                if (IsLetter(c))
                {
                    var tag = ReadStartTag(html, i);
                    var problem = ParserProblem(tag.Name, stack, svgOpen);
                    if (problem != null) return problem;
                    pos = tag.End;
                    if (!Void.Contains(tag.Name) || svgOpen > 0)
                    {
                        if (tag.Slash)
                        {
                            if (svgOpen == 0 && tag.Name != "svg") return $"<{tag.Name}/> is not a self-closing element";
                        }
                        else
                        {
                            stack.Add(tag.Name);
                            if (tag.Name == "svg") svgOpen++;
                        }
                        first = false;
                        if (TextElements.Contains(tag.Name) && svgOpen == 0 && !tag.Slash)
                        {
                            var close = new Regex($"</{tag.Name}(?=[\\s/>])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Match(html[tag.End..]);
                            if (!close.Success) return $"<{tag.Name}> is never closed";
                            i = IndexOfLt(html, tag.End + close.Index);
                            pos = i == -1 ? html.Length : i;
                            continue;
                        }
                    }
                    first = false;
                    i = IndexOfLt(html, tag.End);
                }
                else if (c == '/' && IsLetter(At(i + 2)))
                {
                    var j = i + 2;
                    while (j < html.Length && !IsWs(html[j]) && html[j] != '/' && html[j] != '>') j++;
                    var name = Lower(html[(i + 2)..j]);
                    while (j < html.Length && IsWs(html[j])) j++;
                    if (At(j) != '>' || j >= html.Length) return $"the end tag </{Cut(name, 30)} is malformed";
                    var at = -1;
                    for (var s = stack.Count - 1; s >= 0; s--)
                        if (stack[s] == name) { at = s; break; }
                    if (at == -1) return $"</{Cut(name, 30)}> closes nothing the block opened";
                    if (Formatting.Contains(name) && at != stack.Count - 1 && svgOpen == 0) return $"</{name}> closes <{stack[^1]}> first: the HTML parser rebuilds mis-nested formatting elements";
                    foreach (var skipped in Pop(at).Skip(1))
                        if (!OptionalEnd.Contains(skipped)) return $"<{skipped}> is not closed before </{name}>";
                    if (stack.Count == 0 && html[(j + 1)..] != "") return "the wrapper <div> is closed before the end of the output";
                    pos = j + 1;
                    i = IndexOfLt(html, j + 1);
                }
                else if (c == '!')
                {
                    var m = Marker.Match(html.Substring(i, Math.Min(12, html.Length - i)));
                    var close = m.Success ? html.IndexOf("-->", i + 4, StringComparison.Ordinal) : -1;
                    if (close == -1) return "a comment that is not an engine marker (or is never closed)";
                    pos = close + 3;
                    i = IndexOfLt(html, close + 3);
                }
                else if (c == '?') return "a processing instruction";
                else i = IndexOfLt(html, i + 1);
            }
        }
        catch (Refusal e)
        {
            return e.Message;
        }
        if (first) return "the output does not start with the wrapper <div>";
        return stack.Count == 0 ? null : $"<{stack[0]}> is never closed";
    }
}
