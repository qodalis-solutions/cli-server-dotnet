using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Site;

/// <summary>One problem of a block template: a code, a message and the 1-based line of the offending place.</summary>
public sealed record SiteTemplateIssue(string Code, string Message, int Line);

/// <summary>The result of <see cref="SiteBlockTemplate.Compile"/>: the engine returns a template only when there are no errors.</summary>
public sealed record SiteTemplateCompileResult(bool Compiled, IReadOnlyList<SiteTemplateIssue> Errors, IReadOnlyList<SiteTemplateIssue> Warnings);

/// <summary>
/// The compile and check half of the engine's block template language (<c>compileTemplate</c> of <c>block-template.ts</c>, without the renderer
/// and without the tree the renderer reads): parse, check against the block's fields, check the HTML. Same checks, same order, same codes and lines.
/// </summary>
public static class SiteBlockTemplate
{
    private const int MaxTemplateBytes = 64 * 1024;
    private const int MaxNodes = 2000;
    private const int MaxNesting = 6;
    private const int MaxEachNesting = 3;
    private const int MaxElementDepth = 64;

    private const char Ph = '\uE100';
    private const char Ctrl = '\uE101';

    /// <summary>The JS <c>\s</c> class (not the .NET one: no U+0085, with U+FEFF).</summary>
    private const string Ws = "[\\t\\n\\v\\f\\r \\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff]";
    private const string Name = "[A-Za-z][A-Za-z0-9_]{0,63}";

    private const RegexOptions Opt = RegexOptions.CultureInvariant;
    private static readonly Regex AssetPath = new("\\Aassets/[a-z0-9._/-]{1,150}\\z", Opt);
    private static readonly Regex BadChars = new("[\\u0000-\\u0008\\u000b\\u000e-\\u001f\\u007f\\uE000\\uE001\\uE100\\uE101]", Opt);
    private static readonly Regex ReIf = new($"\\A#if{Ws}+({Name})\\z", Opt);
    private static readonly Regex ReIfEq = new($"\\A#if{Ws}+\\({Ws}*eq{Ws}+({Name}){Ws}+(?:\"([^\"\\\\<>&\\u0000-\\u001f\\u007f\\uE000-\\uE1FF{{}}]{{0,64}})\"|(-?[0-9]{{1,9}}(?:\\.[0-9]{{1,6}})?)){Ws}*\\)\\z", Opt);
    private static readonly Regex ReEach = new($"\\A#each{Ws}+({Name})\\z", Opt);
    private static readonly Regex ReHelper = new($"\\A(md|link|media|button){Ws}+({Name})\\z", Opt);
    private static readonly Regex ReAlt = new($"\\Amedia{Ws}+({Name}){Ws}+\"alt\"\\z", Opt);
    private static readonly Regex ReName = new($"\\A{Name}\\z", Opt);
    private static readonly Regex ReAsset = new($"\\Aasset{Ws}+\"([^\"]*)\"\\z", Opt);

    // ---------------------------------------------------------------- tree

    private sealed class Node
    {
        public string T = "";
        public string Text = "";
        public int Line;
        public string Name = "";
        public string Helper = "text";
        public string FType = "string";
        public string Path = "";
        public bool HasEq;
        public string? EqText;
        public double EqNum;
        public List<Node> Then = [];
        public List<Node> Else = [];
        public List<Node> Body = [];
    }

    private sealed class Frame
    {
        public string Kind = "root";
        public List<Node> List = [];
        public Node? Node;
        public bool InElse;
        public int Open;
    }

    private static bool IsJsWs(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00a0' or '\u1680' or (>= '\u2000' and <= '\u200a') or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff';

    private static string JsTrim(string s)
    {
        var a = 0;
        var b = s.Length;
        while (a < b && IsJsWs(s[a])) a++;
        while (b > a && IsJsWs(s[b - 1])) b--;
        return s[a..b];
    }

    private static int CountNewlines(string s, int from, int to)
    {
        var n = 0;
        for (var i = from; i < to; i++)
            if (s[i] == '\n') n++;
        return n;
    }

    private static int LineAt(string s, int pos) => 1 + CountNewlines(s, 0, Math.Min(pos, s.Length));

    private static string Slice(string s, int max) => s.Length <= max ? s : s[..max];

    private static string JsNum(double d) => d == 0 ? "0" : d.ToString("R", CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- parser

    private static (List<Node> Nodes, List<SiteTemplateIssue> Errors) Parse(string source)
    {
        var errors = new List<SiteTemplateIssue>();
        var root = new Frame { Kind = "root" };
        var stack = new List<Frame> { root };
        var count = 0;
        var pos = 0;
        var line = 1;
        void Err(string code, string message, int at) => errors.Add(new SiteTemplateIssue(code, message, LineAt(source, at)));
        Frame Top() => stack[^1];
        void Push(Node node)
        {
            if (++count > MaxNodes)
            {
                if (count == MaxNodes + 1) Err("template_too_complex", $"A template has at most {MaxNodes} parts.", pos);
                return;
            }
            Top().List.Add(node);
        }
        while (pos < source.Length && errors.Count < 30)
        {
            var start = source.IndexOf("{{", pos, StringComparison.Ordinal);
            var textEnd = start == -1 ? source.Length : start;
            if (textEnd > pos)
            {
                Push(new Node { T = "text", Text = source[pos..textEnd], Line = line });
                line += CountNewlines(source, pos, textEnd);
            }
            if (start == -1) break;
            if (start + 2 < source.Length && source[start + 2] == '{')
            {
                Err("template_raw_output", "Triple braces are not allowed: nothing is ever written without escaping.", start);
                var close = source.IndexOf("}}", start + 3, StringComparison.Ordinal);
                pos = close == -1 ? source.Length : close + 2;
                line += CountNewlines(source, start, pos);
                continue;
            }
            var end = source.IndexOf("}}", start + 2, StringComparison.Ordinal);
            if (end == -1)
            {
                Err("template_syntax", "A {{ is never closed.", start);
                break;
            }
            var inner = source[(start + 2)..end];
            var tagLine = line;
            line = tagLine + CountNewlines(source, start, end + 2);
            pos = end + 2;
            if (inner.Contains("{{", StringComparison.Ordinal))
            {
                Err("template_syntax", "A {{ is never closed.", start);
                continue;
            }
            var body = JsTrim(inner);
            Match m;
            if (body == "children") Push(new Node { T = "children", Line = tagLine });
            else if (body == "@index") Push(new Node { T = "index", Line = tagLine });
            else if ((m = ReIf.Match(body)).Success)
            {
                var node = new Node { T = "if", Name = m.Groups[1].Value, Line = tagLine };
                Push(node);
                if (stack.Count > MaxNesting)
                {
                    Err("template_too_deep", $"Blocks nest at most {MaxNesting} levels.", start);
                    continue;
                }
                stack.Add(new Frame { Kind = "if", List = node.Then, Node = node, Open = tagLine });
            }
            else if ((m = ReIfEq.Match(body)).Success)
            {
                var node = new Node { T = "if", Name = m.Groups[1].Value, Line = tagLine, HasEq = true };
                if (m.Groups[2].Success) node.EqText = m.Groups[2].Value;
                else node.EqNum = double.Parse(m.Groups[3].Value, NumberStyles.Float, CultureInfo.InvariantCulture);
                Push(node);
                if (stack.Count > MaxNesting)
                {
                    Err("template_too_deep", $"Blocks nest at most {MaxNesting} levels.", start);
                    continue;
                }
                stack.Add(new Frame { Kind = "if", List = node.Then, Node = node, Open = tagLine });
            }
            else if ((m = ReEach.Match(body)).Success)
            {
                var node = new Node { T = "each", Name = m.Groups[1].Value, Line = tagLine };
                Push(node);
                if (stack.Count > MaxNesting || stack.Count(f => f.Kind == "each") >= MaxEachNesting)
                {
                    Err("template_too_deep", $"Blocks nest at most {MaxNesting} levels and each at most {MaxEachNesting}.", start);
                    continue;
                }
                stack.Add(new Frame { Kind = "each", List = node.Body, Node = node, Open = tagLine });
            }
            else if (body == "else")
            {
                var f = Top();
                if (f.Kind != "if" || f.InElse) Err("template_unbalanced", "{{else}} belongs inside {{#if}} (once).", start);
                else
                {
                    f.InElse = true;
                    f.List = f.Node!.Else;
                }
            }
            else if (body is "/if" or "/each")
            {
                var f = Top();
                if (f.Kind != body[1..])
                    Err("template_unbalanced", $"{{{{{body}}}}} does not close the open block{(f.Kind == "root" ? " (there is none)" : $" ({{{{#{f.Kind}}}}} from line {f.Open})")}.", start);
                else stack.RemoveAt(stack.Count - 1);
            }
            else if ((m = ReHelper.Match(body)).Success)
                Push(new Node { T = "var", Name = m.Groups[2].Value, Helper = m.Groups[1].Value, Line = tagLine });
            else if ((m = ReAlt.Match(body)).Success)
                Push(new Node { T = "var", Name = m.Groups[1].Value, Helper = "alt", FType = "media", Line = tagLine });
            else if ((m = ReAsset.Match(body)).Success)
            {
                var p = m.Groups[1].Value;
                if (!AssetPath.IsMatch(p) || p.Contains("..", StringComparison.Ordinal) || p.Contains("//", StringComparison.Ordinal))
                    Err("template_asset_path", "{{asset}} takes a path in assets/ of the package, like \"assets/logo.svg\" (a-z, 0-9, . _ / -).", start);
                else Push(new Node { T = "asset", Path = p, Line = tagLine });
            }
            else if (ReName.IsMatch(body)) Push(new Node { T = "var", Name = body, Helper = "text", Line = tagLine });
            else Err("template_syntax", $"\"{{{{{Slice(body, 40)}}}}}\" is not part of the template language.", start);
        }
        if (stack.Count > 1 && errors.Count < 30)
        {
            var f = Top();
            errors.Add(new SiteTemplateIssue("template_unbalanced", $"{{{{#{f.Kind}}}}} from line {f.Open} is never closed.", f.Open));
        }
        return (root.List, errors);
    }

    // ---------------------------------------------------------------- checker (fields)

    private static readonly string[] PlainTypes = ["string", "text", "markdown", "number", "select", "anchor", "anchorRef"];
    private static readonly string[] MdTypes = ["markdown", "text", "string"];

    private sealed class Out
    {
        public List<SiteTemplateIssue> Errors = [];
        public HashSet<string> Assets = new(StringComparer.Ordinal);
        public int Children;
    }

    private static void CheckFields(List<Node> nodes, IReadOnlyList<SiteField> fields, bool inEach, bool container, Func<string, bool>? hasFile, Out o)
    {
        SiteField? Find(string name) => fields.FirstOrDefault(f => f.Name == name);
        string Unknown(string name) => $"The block has no field \"{name}\"{(inEach ? " in the rows of this list" : "")}.";
        foreach (var node in nodes)
        {
            switch (node.T)
            {
                case "text":
                    break;
                case "var":
                {
                    var f = Find(node.Name);
                    if (f == null)
                    {
                        o.Errors.Add(new("unknown_field", Unknown(node.Name), node.Line));
                        break;
                    }
                    node.FType = f.Type;
                    var allowed = node.Helper == "text" ? PlainTypes : node.Helper == "md" ? MdTypes : node.Helper is "link" or "button" ? ["link"] : new[] { "media" };
                    if (!allowed.Contains(f.Type))
                    {
                        var helper = node.Helper == "text" ? "" : node.Helper == "alt" ? "media … \"alt\" " : node.Helper + " ";
                        o.Errors.Add(new("wrong_field_type", $"{{{{{helper}{node.Name}}}}} needs a field of type {string.Join(", ", allowed)}, but {node.Name} is {f.Type}.", node.Line));
                    }
                    break;
                }
                case "asset":
                    o.Assets.Add(node.Path);
                    if (hasFile != null && !hasFile(node.Path))
                        o.Errors.Add(new("missing_file", $"The package has no file {node.Path}.", node.Line));
                    break;
                case "url":
                    break;
                case "children":
                    if (++o.Children > 1)
                        o.Errors.Add(new("children_repeated", "{{children}} can be used once in a template: write it where the child blocks go.", node.Line));
                    if (inEach) o.Errors.Add(new("children_in_each", "{{children}} cannot be used inside {{#each}}.", node.Line));
                    else if (!container)
                        o.Errors.Add(new("children_not_allowed", "The block is not a container: set \"container\": true to use {{children}}.", node.Line));
                    break;
                case "index":
                    if (!inEach) o.Errors.Add(new("index_outside_each", "{{@index}} only exists inside {{#each}}.", node.Line));
                    break;
                case "if":
                {
                    var f = Find(node.Name);
                    if (f == null) o.Errors.Add(new("unknown_field", Unknown(node.Name), node.Line));
                    else
                    {
                        node.FType = f.Type;
                        if (node.HasEq)
                        {
                            var textual = f.Type is "select" or "string" or "text";
                            var isText = node.EqText != null;
                            if (!(textual || f.Type == "number"))
                                o.Errors.Add(new("wrong_field_type", $"(eq {node.Name} ...) compares a field of type select, string, text or number, but {node.Name} is {f.Type}.", node.Line));
                            else if (!isText && !(f.Type is "number" or "select"))
                                o.Errors.Add(new("wrong_field_type", $"(eq {node.Name} {JsNum(node.EqNum)}) compares a number with a {f.Type} field: write the value in quotes.", node.Line));
                            else if (isText && f.Type == "number")
                                o.Errors.Add(new("wrong_field_type", $"(eq {node.Name} \"{node.EqText}\") compares text with a number field: write the number without quotes.", node.Line));
                        }
                    }
                    CheckFields(node.Then, fields, inEach, container, hasFile, o);
                    CheckFields(node.Else, fields, inEach, container, hasFile, o);
                    break;
                }
                case "each":
                {
                    var f = Find(node.Name);
                    if (f == null)
                    {
                        o.Errors.Add(new("unknown_field", Unknown(node.Name), node.Line));
                        CheckFields(node.Body, [], true, container, hasFile, o);
                    }
                    else if (f.Type != "list")
                        o.Errors.Add(new("wrong_field_type", $"{{{{#each {node.Name}}}}} needs a field of type list, but {node.Name} is {f.Type}.", node.Line));
                    else CheckFields(node.Body, f.ItemFields ?? [], true, container, hasFile, o);
                    break;
                }
            }
        }
    }

    // ---------------------------------------------------------------- HTML rules

    private static HashSet<string> Set(params string[] items) => new(items, StringComparer.Ordinal);

    private static readonly HashSet<string> ForbiddenElements = Set(
        "script", "style", "iframe", "object", "embed", "base", "meta", "link", "form",
        "frame", "frameset", "applet", "param", "noscript", "noembed", "noframes", "xmp", "plaintext", "listing", "template", "portal", "fencedframe",
        "math", "animate", "animatemotion", "animatetransform", "set", "foreignobject", "html", "head", "body",
        "svg");
    private static readonly HashSet<string> VoidElements = Set("area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "param", "source", "track", "wbr");
    private static readonly HashSet<string> OptionalEnd = Set("p", "li", "dt", "dd", "tr", "td", "th", "thead", "tbody", "tfoot", "option", "optgroup", "colgroup", "caption", "rt", "rp");
    private static readonly HashSet<string> Rcdata = Set("textarea", "title");
    private static readonly HashSet<string> UrlAttributes = Set("href", "src", "srcset", "action", "formaction", "poster", "data", "cite", "background", "longdesc", "ping", "manifest", "codebase", "usemap", "icon", "dynsrc", "lowsrc", "xlink:href", "attributionsrc", "imagesrcset", "profile", "archive", "classid");
    private static readonly HashSet<string> GlobalAttributes = Set("class", "id", "title", "lang", "dir", "role", "tabindex", "hidden", "translate", "inert", "itemscope", "itemprop", "itemtype", "itemid", "itemref");
    private static readonly Dictionary<string, HashSet<string>> ElementAttributes = new(StringComparer.Ordinal)
    {
        ["a"] = Set("href", "target", "rel", "hreflang", "download", "type", "referrerpolicy"),
        ["area"] = Set("href", "alt", "shape", "coords", "target", "rel", "download", "referrerpolicy"),
        ["map"] = Set("name"),
        ["img"] = Set("src", "srcset", "sizes", "alt", "width", "height", "loading", "decoding", "fetchpriority", "crossorigin", "referrerpolicy", "usemap", "ismap"),
        ["source"] = Set("src", "srcset", "sizes", "media", "type", "width", "height"),
        ["video"] = Set("src", "poster", "controls", "autoplay", "loop", "muted", "playsinline", "preload", "width", "height", "crossorigin"),
        ["audio"] = Set("src", "controls", "autoplay", "loop", "muted", "preload", "crossorigin"),
        ["track"] = Set("src", "kind", "srclang", "label", "default"),
        ["canvas"] = Set("width", "height"),
        ["col"] = Set("span"),
        ["colgroup"] = Set("span"),
        ["td"] = Set("colspan", "rowspan", "headers"),
        ["th"] = Set("colspan", "rowspan", "headers", "scope", "abbr"),
        ["ol"] = Set("start", "reversed", "type"),
        ["li"] = Set("value"),
        ["blockquote"] = Set("cite"),
        ["q"] = Set("cite"),
        ["del"] = Set("cite", "datetime"),
        ["ins"] = Set("cite", "datetime"),
        ["time"] = Set("datetime"),
        ["data"] = Set("value"),
        ["details"] = Set("open", "name"),
        ["dialog"] = Set("open"),
        ["button"] = Set("type", "disabled", "name", "value"),
        ["input"] = Set("type", "name", "value", "placeholder", "required", "disabled", "checked", "min", "max", "step", "maxlength", "minlength", "pattern", "readonly", "autocomplete", "size", "multiple", "accept", "list"),
        ["label"] = Set("for"),
        ["select"] = Set("name", "multiple", "disabled", "required", "size"),
        ["option"] = Set("value", "selected", "disabled", "label"),
        ["optgroup"] = Set("label", "disabled"),
        ["textarea"] = Set("name", "rows", "cols", "placeholder", "required", "disabled", "readonly", "maxlength", "minlength", "wrap"),
        ["fieldset"] = Set("disabled", "name"),
        ["output"] = Set("for", "name"),
        ["meter"] = Set("value", "min", "max", "low", "high", "optimum"),
        ["progress"] = Set("value", "max"),
    };
    private static readonly HashSet<string> ReservedDomNames = new(new[]
    {
        "getElementById", "getElementsByClassName", "getElementsByName", "getElementsByTagName", "querySelector", "querySelectorAll", "createElement", "createTextNode", "createEvent", "cookie", "body", "head",
        "forms", "images", "links", "scripts", "all", "anchors", "embeds", "plugins", "applets", "documentElement", "defaultView", "currentScript", "readyState", "title", "URL", "domain", "referrer", "implementation",
        "activeElement", "styleSheets", "fonts", "write", "writeln", "open", "close", "addEventListener", "removeEventListener", "dispatchEvent", "designMode", "compatMode", "characterSet",
        "window", "self", "top", "parent", "frames", "opener", "location", "name", "document", "history", "navigator", "fetch", "localStorage", "sessionStorage", "postMessage", "setTimeout", "setInterval",
        "clearTimeout", "clearInterval", "XMLHttpRequest", "dataLayer", "matchMedia", "getComputedStyle", "requestAnimationFrame", "IntersectionObserver", "MutationObserver", "customElements", "crypto", "performance",
        "origin", "length", "status", "event", "console", "screen", "alert", "confirm", "prompt",
        "qs", "qd", "qodalis", "__qs", "__qd",
    }.Select(x => x.ToLowerInvariant()), StringComparer.Ordinal);
    private static readonly Regex ReservedDomPrefix = new("\\A(?:(?:qs|qd)[-_]|__)", Opt);
    private static readonly HashSet<string> ReferrerPolicies = Set("no-referrer", "same-origin", "strict-origin", "strict-origin-when-cross-origin");
    private static readonly HashSet<string> ForbiddenAttributes = Set("style", "srcdoc", "formaction", "form", "formtarget", "formmethod", "formenctype", "formnovalidate", "enctype", "ping");
    private static readonly HashSet<string> DeniedSchemes = Set("javascript", "vbscript", "livescript", "mocha", "data", "blob", "file", "filesystem");
    private static readonly HashSet<string> LinkSchemes = Set("http", "https", "mailto", "tel");
    private static readonly HashSet<string> ChildrenParents = Set("div", "section", "article", "li", "td", "figure", "main", "aside", "header", "footer", "nav", "form", "fieldset", "details", "blockquote");
    private static readonly HashSet<string> ButtonBadAncestors = Set("a", "button", "label", "form");
    private static readonly HashSet<string> ButtonBadParents = Set("a", "label", "form", "dt", "figcaption", "legend", "address");
    private static readonly HashSet<string> MarkdownBadParents = Set("p", "h1", "h2", "h3", "h4", "h5", "h6", "ul", "ol", "menu", "dl", "table", "thead", "tbody", "tfoot", "tr", "colgroup", "select", "optgroup", "datalist", "option", "button", "summary", "caption");
    private static readonly HashSet<string> RootNeedsParent = Set("li", "dt", "dd", "tr", "td", "th", "thead", "tbody", "tfoot", "colgroup", "col", "caption", "option", "optgroup", "rt", "rp");
    private static readonly HashSet<string> IdReferences = Set("for", "list", "headers", "itemref", "usemap", "aria-labelledby", "aria-describedby", "aria-controls", "aria-owns", "aria-activedescendant", "aria-details", "aria-errormessage", "aria-flowto");
    private static readonly Dictionary<string, string> Entities = new(StringComparer.Ordinal)
    {
        ["amp"] = "&", ["AMP"] = "&", ["lt"] = "<", ["LT"] = "<", ["gt"] = ">", ["GT"] = ">", ["quot"] = "\"", ["QUOT"] = "\"", ["apos"] = "'", ["colon"] = ":", ["Tab"] = "\t", ["NewLine"] = "\n", ["nbsp"] = "\u00a0", ["lpar"] = "(", ["rpar"] = ")", ["sol"] = "/", ["bsol"] = "\\", ["num"] = "#",
        ["semi"] = ";", ["comma"] = ",", ["period"] = ".", ["excl"] = "!", ["quest"] = "?", ["equals"] = "=", ["plus"] = "+", ["percnt"] = "%", ["lsqb"] = "[", ["rsqb"] = "]", ["lbrack"] = "[", ["rbrack"] = "]", ["lcub"] = "{", ["rcub"] = "}", ["lbrace"] = "{", ["rbrace"] = "}",
    };

    // The parser tables of script-forms.ts (parserProblem), as in SiteBuiltChecks (private there).
    private static readonly HashSet<string> ClosesP = Set(
        "address", "article", "aside", "blockquote", "center", "details", "dialog", "dir", "div", "dl", "fieldset", "figcaption", "figure", "footer", "header", "hgroup", "main", "menu", "nav", "ol",
        "p", "search", "section", "summary", "ul", "h1", "h2", "h3", "h4", "h5", "h6", "pre", "listing", "form", "plaintext", "table", "xmp", "hr", "li", "dd", "dt");
    private static readonly HashSet<string> ScopeBoundary = Set("applet", "caption", "html", "table", "td", "th", "marquee", "object", "template", "button");
    private static readonly HashSet<string> Special = Set(
        "address", "applet", "area", "article", "aside", "base", "basefont", "bgsound", "blockquote", "body", "br", "button", "caption", "center", "col", "colgroup", "dd", "details", "dir", "div", "dl", "dt",
        "embed", "fieldset", "figcaption", "figure", "footer", "form", "frame", "frameset", "h1", "h2", "h3", "h4", "h5", "h6", "head", "header", "hgroup", "hr", "html", "iframe", "img", "input", "keygen",
        "li", "link", "listing", "main", "marquee", "menu", "meta", "nav", "noembed", "noframes", "noscript", "object", "ol", "p", "param", "plaintext", "pre", "script", "search", "section", "select",
        "source", "style", "summary", "table", "tbody", "td", "template", "textarea", "tfoot", "th", "thead", "title", "tr", "track", "ul", "wbr", "xmp");
    private static readonly Dictionary<string, string[]> TableContext = new(StringComparer.Ordinal)
    {
        ["table"] = ["caption", "colgroup", "thead", "tbody", "tfoot"], ["thead"] = ["tr"], ["tbody"] = ["tr"], ["tfoot"] = ["tr"], ["tr"] = ["td", "th"], ["colgroup"] = ["col"],
    };
    private static readonly Dictionary<string, string[]> NeedsParent = new(StringComparer.Ordinal)
    {
        ["caption"] = ["table"], ["colgroup"] = ["table"], ["thead"] = ["table"], ["tbody"] = ["table"], ["tfoot"] = ["table"], ["tr"] = ["thead", "tbody", "tfoot"], ["td"] = ["tr"], ["th"] = ["tr"],
        ["col"] = ["colgroup"], ["optgroup"] = ["select"], ["option"] = ["select", "optgroup", "datalist"],
    };
    private static readonly HashSet<string> ParserSpecial = Set("html", "head", "body", "frame", "frameset", "image", "isindex", "keygen", "math", "noscript", "template", "plaintext", "xmp", "noembed", "noframes", "style", "rb", "rtc");
    private static readonly HashSet<string> Breakout = Set(
        "b", "big", "blockquote", "body", "br", "center", "code", "dd", "div", "dl", "dt", "em", "embed", "h1", "h2", "h3", "h4", "h5", "h6", "head", "hr", "i", "img", "li", "listing", "menu", "meta", "nobr",
        "ol", "p", "pre", "ruby", "s", "small", "span", "strong", "strike", "sub", "sup", "table", "tt", "u", "ul", "var", "font");
    private static readonly HashSet<string> IntegrationPoints = Set("foreignobject", "desc", "title");
    private static readonly Regex Heading = new("\\Ah[1-6]\\z", Opt);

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

    // ---------------------------------------------------------------- addresses

    private static readonly Regex Reference = new("&#[xX]([0-9a-fA-F]+);?|&#([0-9]+);?|&([A-Za-z][A-Za-z0-9]*);?", Opt);
    private static readonly Regex PathChar = new("[/?#]", Opt);

    private static (string Value, bool Unknown, bool UnknownBeforePath) DecodeReferences(string raw)
    {
        var unknown = false;
        var unknownBeforePath = false;
        var pathSeen = false;
        var scanned = 0;
        var value = Reference.Replace(raw, m =>
        {
            var at = m.Index;
            if (!pathSeen)
            {
                pathSeen = PathChar.IsMatch(raw[scanned..at]);
                scanned = at;
            }
            if (m.Groups[1].Success || m.Groups[2].Success)
            {
                var hex = m.Groups[1].Success;
                var digits = (hex ? m.Groups[1].Value : m.Groups[2].Value).TrimStart('0');
                if (digits.Length == 0 || digits.Length > (hex ? 6 : 8)) return "\uFFFD";
                var cp = long.Parse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture);
                return cp == 0 || cp > 0x10ffff || (cp >= 0xd800 && cp <= 0xdfff) ? "\uFFFD" : char.ConvertFromUtf32((int)cp);
            }
            if (Entities.TryGetValue(m.Groups[3].Value, out var v)) return v;
            unknown = true;
            if (!pathSeen) unknownBeforePath = true;
            return m.Value;
        });
        return (value, unknown, unknownBeforePath);
    }

    private static readonly Regex StripChars = new("[\\t\\n\\r]", Opt);
    private static readonly Regex LeadingControl = new("\\A[\\u0000-\\u0020]+", Opt);
    private static string StripUrl(string decoded) => LeadingControl.Replace(StripChars.Replace(decoded, ""), "");

    private static (string Value, bool UnknownEntityBeforePath) NormalizeUrl(string raw)
    {
        var d = DecodeReferences(raw);
        return (StripUrl(d.Value), d.UnknownBeforePath);
    }

    private static List<string> SrcsetUrls(string value)
    {
        static bool IsWs(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';
        var urls = new List<string>();
        var n = value.Length;
        var i = 0;
        while (i < n)
        {
            while (i < n && (IsWs(value[i]) || value[i] == ',')) i++;
            if (i >= n) break;
            var start = i;
            while (i < n && !IsWs(value[i])) i++;
            var url = value[start..i];
            if (url.EndsWith(','))
            {
                urls.Add(url.TrimEnd(','));
                continue;
            }
            urls.Add(url);
            var depth = 0;
            while (i < n)
            {
                var c = value[i++];
                if (c == '(') depth++;
                else if (c == ')' && depth > 0) depth--;
                else if (c == ',' && depth == 0) break;
            }
        }
        return urls;
    }

    private static string Ci(string s) => string.Concat(s.Select(c => char.IsAsciiLetter(c) ? $"[{char.ToLowerInvariant(c)}{char.ToUpperInvariant(c)}]" : Regex.Escape(c.ToString())));
    private static readonly Regex DoubleSlash = new("\\A[/\\\\]{2}", Opt);
    private static readonly Regex SchemeRe = new("\\A([A-Za-z][A-Za-z0-9+.-]*):", Opt);
    private static readonly Regex DataImage = new($"\\A{Ci("data:image/")}[a-zA-Z0-9.+-]+[;,]", Opt);
    private static readonly Regex SafeStart = new($"\\A(?:{Ci("http")}[sS]?:|{Ci("mailto:")}|{Ci("tel:")})", Opt);
    private static readonly Regex HasDelimiterFirst = new("\\A[^:]*?[/?#]", Opt);

    private static string? CheckStaticUrl(string tag, string attr, string raw)
    {
        var (value, unknown) = NormalizeUrl(raw);
        return CheckDecodedUrl(tag, attr, value, unknown);
    }

    private static string? CheckDecodedUrl(string tag, string attr, string value, bool unknownEntityBeforePath)
    {
        if (unknownEntityBeforePath) return "The address uses a character reference the checker cannot read before its path: write the address plainly.";
        if (DoubleSlash.IsMatch(value)) return "An address that starts with // goes to another site: use a path of this site, or https://host/... in the href of a link.";
        var scheme = SchemeRe.Match(value);
        if (!scheme.Success) return null;
        var name = SiteSvgCheck.AsciiLower(scheme.Groups[1].Value);
        if (name == "data")
        {
            if (tag == "img" && attr == "src" && DataImage.IsMatch(value)) return null;
            return "A data: address is only allowed for an image (<img src>).";
        }
        if (DeniedSchemes.Contains(name)) return $"The {name}: address scheme is not allowed.";
        if (!LinkSchemes.Contains(name)) return $"The {name}: address scheme is not allowed.";
        if (tag != "a" || attr != "href")
            return $"An address with {name}: goes to another site and is only allowed in the href of a link (<a href>); images, scripts and media are files of the package.";
        return null;
    }

    // ---------------------------------------------------------------- HTML check

    private sealed class PhEntry
    {
        public Node Node = null!;
    }

    private sealed class Part
    {
        public string? S;
        public int PhIdx;
        public bool IsS => S != null;
    }

    private sealed class Tok
    {
        public bool Open;
        public string Name = "";
        public int Start;
        public int End;
        public int Gt;
    }

    private sealed record IdRef(string Key, string Attr, int Line);

    private sealed class IdSink
    {
        public HashSet<string> Defs = new(StringComparer.Ordinal);
        public List<IdRef> Refs = [];
    }

    private static readonly Regex AttrNameRe = new("\\A[A-Za-z_:][A-Za-z0-9_:.-]*\\z", Opt);
    private static readonly Regex DataAriaRe = new("\\A(?:data|aria)-[a-z0-9_.:-]+\\z", Opt);
    private static readonly Regex IdPrefixRe = new("\\A[A-Za-z][A-Za-z0-9]*[-_]", Opt);
    private static readonly Regex ElementNameRe = new("\\A[A-Za-z][A-Za-z0-9:_-]*\\z", Opt);
    private static readonly Regex EndNameRe = new("\\A[a-z][a-z0-9:_-]*\\z", Opt);
    private static readonly Regex Split = new("&#?[A-Za-z0-9]*(?=[\\uE100\\uE101]|\\z)", Opt);
    private static readonly Regex NsPrefix = new("\\A[a-z]+:", Opt);
    private static readonly Regex UsemapHash = new("\\A#", Opt);

    private static bool IsLetter(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
    private static bool IsWs(char c) => c is ' ' or '\t' or '\n' or '\r' or '\f';

    private static (List<SiteTemplateIssue> Errors, List<Tok> Tokens) CheckHtml(string text, List<PhEntry> phs, Func<int, int> lineOf, IdSink ids)
    {
        var errors = new List<SiteTemplateIssue>();
        var tokens = new List<Tok>();
        var n = text.Length;
        var phIndex = new Dictionary<int, int>();
        {
            var k = 0;
            for (var p = text.IndexOf(Ph); p != -1; p = text.IndexOf(Ph, p + 1)) phIndex[p] = k++;
        }
        void Err(string code, string message, int at)
        {
            if (errors.Count < 30) errors.Add(new SiteTemplateIssue(code, message, lineOf(at)));
        }
        char At(int k) => k >= 0 && k < n ? text[k] : '\0';
        Node? PhNode(int k) => k >= 0 && k < phs.Count ? phs[k].Node : null;
        void ControlOutside(int at) => Err("control_tag_outside_content", "{{#if}}, {{#each}}, {{else}} and their ends can only stand in the content of an element, never inside a tag, an attribute, a comment or the text of <textarea> or <title>.", at);
        void ValueTagOutside(string name, int at) => Err("html_tag_outside_content", $"{{{{{name}}}}} writes HTML and can only stand in the content of an element, never inside a tag, an attribute or the text of <textarea> or <title>.", at);
        (bool Ok, string Name) EscapedOnly(int k)
        {
            var node = PhNode(k);
            if (node == null) return (true, "");
            if (node.T == "children") return (false, "children");
            if (node.T == "var" && (node.Helper == "md" || node.Helper == "button")) return (false, $"{node.Helper} {node.Name}");
            return (true, "");
        }
        string PartsText(List<Part> parts, string forPh) => string.Concat(parts.Select(p => p.IsS ? p.S! : forPh));

        void CheckAttribute(string tag, string local, string name, List<Part> parts, int at)
        {
            _ = tag;
            var lname = name.ToLowerInvariant();
            if (!AttrNameRe.IsMatch(name))
            {
                Err("invalid_attribute", $"\"{Slice(name, 30)}\" is not a valid attribute name.", at);
                return;
            }
            if (lname.StartsWith("on", StringComparison.Ordinal))
            {
                Err("event_handler_attribute", $"The attribute {name} is an event handler: attach behaviour with data-* attributes and a script of the theme.", at);
                return;
            }
            if (ForbiddenAttributes.Contains(lname))
            {
                Err(lname == "style" ? "style_attribute" : "forbidden_attribute", $"The attribute {name} is not allowed{(lname == "style" ? ": use classes and the theme's stylesheet" : "")}.", at);
                return;
            }
            if (lname == "data-block-id" || lname.StartsWith("data-qs-", StringComparison.Ordinal))
            {
                Err("reserved_attribute", $"{name} is written by the engine for the editor.", at);
                return;
            }
            if (!ForbiddenElements.Contains(local) && !(GlobalAttributes.Contains(lname) || DataAriaRe.IsMatch(lname) || (ElementAttributes.TryGetValue(local, out var ea) && ea.Contains(lname))))
            {
                Err("unknown_attribute", $"The attribute {Slice(name, 30)} is not one the engine allows on <{local}>: a template may use the global attributes (class, id, title, lang, dir, role, tabindex, hidden, aria-*, data-*) and the usual ones of the element.", at);
                return;
            }
            if (parts.Any(p => p.IsS && p.S!.Contains('<')))
            {
                Err("less_than_in_attribute", $"The value of {Slice(name, 30)} holds a \"<\": write &lt; (the build refuses a raw < in an attribute, and percent-encode it, %3C, in a data: address).", at);
                return;
            }
            if (lname is "referrerpolicy" or "crossorigin")
            {
                var value = PartsText(parts, "\uE100").ToLowerInvariant();
                if (lname == "referrerpolicy" ? !ReferrerPolicies.Contains(value) : value != "" && value != "anonymous")
                    Err("unsafe_attribute_value", lname == "referrerpolicy"
                        ? "referrerpolicy may be no-referrer, same-origin, strict-origin or strict-origin-when-cross-origin, written out: the others send more than the default does."
                        : "crossorigin may be empty or \"anonymous\", written out: \"use-credentials\" sends cookies to another site.", at);
                return;
            }
            var tags = parts.Where(p => !p.IsS).ToList();
            foreach (var t in tags)
            {
                var v = EscapedOnly(t.PhIdx);
                if (!v.Ok)
                {
                    ValueTagOutside(v.Name, at);
                    return;
                }
            }
            if (lname is "id" or "name")
            {
                if (tags.Count > 0)
                {
                    var first = parts.Count > 0 ? parts[0] : null;
                    if (first == null || !first.IsS || !IdPrefixRe.IsMatch(first.S!) || ReservedDomPrefix.IsMatch(first.S!.ToLowerInvariant()))
                        Err("dom_name_needs_prefix", $"An {lname} built from a field starts with a fixed prefix of letters and digits that ends in - or _ ({lname}=\"item-{{{{x}}}}\"): a value an editor types could be the name of something a script reads (DOM clobbering). Not qs-, qd- or __.", at);
                }
                else
                {
                    var fixedName = PartsText(parts, "").ToLowerInvariant();
                    if (ReservedDomNames.Contains(fixedName) || (ReservedDomPrefix.IsMatch(fixedName) && fixedName != ""))
                        Err("reserved_dom_name", $"The {lname} \"{Slice(fixedName, 30)}\" is the name of something that scripts read from the document or the window (or starts with qs-, qd-, __, which are the engine's): choose another one.", at);
                }
            }
            {
                string Key(List<Part> list) => string.Concat(list.Select(p =>
                {
                    if (p.IsS) return p.S!;
                    var nd = PhNode(p.PhIdx);
                    var helper = nd is { T: "var" } ? nd.Helper : "";
                    var nm = nd is { T: "var" } ? nd.Name : "";
                    return $"\uE100{helper}:{nm}\uE100";
                }));
                if (lname == "id" || (lname == "name" && local == "map")) ids.Defs.Add(Key(parts));
                else if (IdReferences.Contains(lname) || (lname == "name" && local == "details"))
                {
                    var k = Key(parts);
                    var names = tags.Count == 0 ? k.Split([' ', '\t', '\n', '\f', '\r'], StringSplitOptions.RemoveEmptyEntries) : [k];
                    foreach (var nm in names)
                        ids.Refs.Add(new IdRef(lname == "usemap" ? UsemapHash.Replace(nm, "") : nm, lname, lineOf(at)));
                }
            }
            if (lname == "target")
            {
                var value = PartsText(parts, "\uE100");
                if (value != "_blank" && value != "_self")
                    Err("invalid_target", "target is \"_blank\" or \"_self\", written out: a link opens in this window or in a new one (the engine adds rel=\"noopener noreferrer\").", at);
                return;
            }
            if (!UrlAttributes.Contains(lname) && !UrlAttributes.Contains(NsPrefix.Replace(lname, "")))
                return;
            var isSrcset = lname == "srcset";
            if (tags.Count == 0)
            {
                var value = PartsText(parts, "");
                if (isSrcset)
                {
                    var decoded = DecodeReferences(value);
                    if (decoded.Unknown)
                    {
                        Err("unsafe_url", "A srcset uses a character reference the checker cannot read: write the value plainly.", at);
                        return;
                    }
                    foreach (var url in SrcsetUrls(decoded.Value))
                    {
                        var badSrc = CheckDecodedUrl(local, lname, StripUrl(url), false);
                        if (badSrc != null)
                        {
                            Err("unsafe_url", badSrc, at);
                            return;
                        }
                    }
                    return;
                }
                var bad0 = CheckStaticUrl(local, lname, value);
                if (bad0 != null) Err("unsafe_url", bad0, at);
                return;
            }
            if (isSrcset)
            {
                Err("unsafe_url_template", "A srcset cannot hold template tags.", at);
                return;
            }
            var onlyTag = parts.Count == 1 && !parts[0].IsS ? PhNode(parts[0].PhIdx) : null;
            if (onlyTag != null && ((onlyTag.T == "var" && (onlyTag.Helper is "link" or "media" || (onlyTag.Helper == "text" && onlyTag.FType == "anchorRef"))) || onlyTag.T == "asset"))
                return;
            if (tags.Any(t => PhNode(t.PhIdx) is { T: "var", Helper: "text", FType: "anchorRef" }))
            {
                Err("anchor_ref_prefix", "A field of type anchorRef writes #name itself: use it alone as the whole address, href=\"{{target}}\".", at);
                return;
            }
            var f0 = parts.Count > 0 ? parts[0] : null;
            if (f0 == null || !f0.IsS)
            {
                Err("unsafe_url_template", "An address that starts with a value of a field could say javascript:. Start it with a fixed part (/path/, #, https://host/) or use {{link field}}.", at);
                return;
            }
            var (nv, unknownBefore) = NormalizeUrl(f0.S!);
            if (unknownBefore || !(SafeStart.IsMatch(nv) || HasDelimiterFirst.IsMatch(nv)))
            {
                Err("unsafe_url_template", "An address that mixes fixed text and a field needs a fixed start that settles where it goes (/path/, #, ?, https://host/) or use {{link field}}.", at);
                return;
            }
            var bad = CheckStaticUrl(local, lname, f0.S!);
            if (bad != null) Err("unsafe_url", bad, at);
        }

        int ReadStartTag(int i)
        {
            var j = i + 1;
            while (j < n && !IsWs(text[j]) && text[j] != '/' && text[j] != '>')
            {
                if (text[j] == Ctrl)
                {
                    ControlOutside(j);
                    return n;
                }
                if (text[j] == Ph)
                {
                    Err("template_tag_in_markup", "A template tag cannot be part of an element name.", j);
                    return n;
                }
                j++;
            }
            var name = text[(i + 1)..j];
            if (!ElementNameRe.IsMatch(name))
            {
                Err("invalid_element", $"\"{Slice(name, 30)}\" is not a valid element name.", i);
                return n;
            }
            var lower = name.ToLowerInvariant();
            var local = lower[(lower.LastIndexOf(':') + 1)..];
            if (ForbiddenElements.Contains(lower) || ForbiddenElements.Contains(local))
                Err("forbidden_element", local is "svg" or "math"
                    ? $"The element <{lower}> is not allowed in a template: draw with an <img> and {{{{asset \"assets/x.svg\"}}}}."
                    : $"The element <{lower}> is not allowed in a template.", i);
            for (; ; )
            {
                while (j < n && IsWs(text[j])) j++;
                if (j >= n)
                {
                    Err("unterminated_tag", $"The tag <{lower} is never closed.", i);
                    return n;
                }
                var c = text[j];
                if (c == '>') break;
                if (c == '/')
                {
                    if (At(j + 1) == '>')
                    {
                        j++;
                        break;
                    }
                    j++;
                    continue;
                }
                if (c == Ctrl)
                {
                    ControlOutside(j);
                    return n;
                }
                if (c == Ph)
                {
                    Err("template_tag_in_markup", "A template tag can only be used in text and inside a quoted attribute value.", j);
                    return n;
                }
                var nameStart = j;
                j++;
                while (j < n && !IsWs(text[j]) && text[j] != '/' && text[j] != '>' && text[j] != '=')
                {
                    if (text[j] == Ctrl)
                    {
                        ControlOutside(j);
                        return n;
                    }
                    if (text[j] == Ph)
                    {
                        Err("template_tag_in_markup", "A template tag cannot be part of an attribute name.", j);
                        return n;
                    }
                    j++;
                }
                var attrName = text[nameStart..j];
                var k = j;
                while (k < n && IsWs(text[k])) k++;
                var parts = new List<Part>();
                if (At(k) == '=')
                {
                    k++;
                    while (k < n && IsWs(text[k])) k++;
                    var q = At(k);
                    if (k < n && (q == '"' || q == '\''))
                    {
                        var m = k + 1;
                        var buf = new StringBuilder();
                        while (m < n && text[m] != q)
                        {
                            if (text[m] == Ctrl)
                            {
                                ControlOutside(m);
                                return n;
                            }
                            if (text[m] == Ph)
                            {
                                if (buf.Length > 0)
                                {
                                    parts.Add(new Part { S = buf.ToString() });
                                    buf.Clear();
                                }
                                parts.Add(new Part { PhIdx = phIndex.TryGetValue(m, out var pi) ? pi : 0 });
                            }
                            else buf.Append(text[m]);
                            m++;
                        }
                        if (m >= n)
                        {
                            Err("unterminated_tag", $"The attribute {Slice(attrName, 30)} of <{lower}> is never closed.", i);
                            return n;
                        }
                        if (buf.Length > 0) parts.Add(new Part { S = buf.ToString() });
                        j = m + 1;
                    }
                    else
                    {
                        var m = k;
                        var buf = new StringBuilder();
                        while (m < n && !IsWs(text[m]) && text[m] != '>')
                        {
                            if (text[m] == Ctrl)
                            {
                                ControlOutside(m);
                                return n;
                            }
                            if (text[m] == Ph)
                            {
                                Err("template_tag_in_markup", "A template tag in an attribute value needs quotes around the value.", m);
                                return n;
                            }
                            buf.Append(text[m]);
                            m++;
                        }
                        parts.Add(new Part { S = buf.ToString() });
                        j = m;
                    }
                }
                else parts.Add(new Part { S = "" });
                CheckAttribute(lower, local, attrName, parts, i);
            }
            tokens.Add(new Tok { Open = true, Name = lower, Start = i, End = j + 1, Gt = j });
            var next = j + 1;
            if (Rcdata.Contains(lower))
            {
                var re = new Regex($"</{Ci(lower)}(?=[ \\t\\n\\r\\f\\v\\u00a0\\u1680\\u2000-\\u200a\\u2028\\u2029\\u202f\\u205f\\u3000\\ufeff/>])", Opt);
                var close = next <= n ? re.Match(text, next) : Match.Empty;
                if (!close.Success)
                {
                    Err("unclosed_element", $"<{lower}> is never closed: everything after it would become its text.", i);
                    return n;
                }
                var markup = false;
                for (var p = next; p < close.Index; p++)
                {
                    var ch = text[p];
                    if (ch == '<' && !markup)
                    {
                        markup = true;
                        Err("rcdata_markup", $"The text of <{lower}> holds no \"<\": write &lt; (an element would be read as text there, and the checks cannot see it).", p);
                    }
                    else if (ch == Ctrl) ControlOutside(p);
                    else if (ch == Ph)
                    {
                        var v = EscapedOnly(phIndex.TryGetValue(p, out var pi) ? pi : -1);
                        if (!v.Ok) ValueTagOutside(v.Name, p);
                    }
                }
                next = close.Index;
            }
            return next;
        }

        var i = 0;
        while (i < n && errors.Count < 30)
        {
            if (text[i] != '<')
            {
                i++;
                continue;
            }
            var c = At(i + 1);
            if (IsLetter(c)) i = ReadStartTag(i);
            else if (c == '/')
            {
                var d = At(i + 2);
                if (!IsLetter(d))
                {
                    Err("template_markup_declaration", "A \"</\" must be followed by an element name.", i);
                    i += 2;
                    continue;
                }
                var j = i + 2;
                while (j < n && !IsWs(text[j]) && text[j] != '>' && text[j] != '/')
                {
                    if (text[j] == Ph || text[j] == Ctrl)
                    {
                        if (text[j] == Ctrl) ControlOutside(j);
                        else Err("template_tag_in_markup", "A template tag cannot be part of an element name.", j);
                        return (errors, tokens);
                    }
                    j++;
                }
                var name = text[(i + 2)..j].ToLowerInvariant();
                var k = j;
                while (k < n && IsWs(text[k])) k++;
                if (At(k) != '>' || k >= n || !EndNameRe.IsMatch(name))
                {
                    Err("invalid_end_tag", $"The end tag </{Slice(name, 30)} is malformed.", i);
                    i = j;
                    continue;
                }
                tokens.Add(new Tok { Open = false, Name = name, Start = i, End = k + 1, Gt = k });
                i = k + 1;
            }
            else if (c == '!' || c == '?')
            {
                Err("template_markup_declaration", "Comments, <!doctype>, <![CDATA[ and <? are not allowed in a template.", i);
                i += 2;
            }
            else if (c == Ph || c == Ctrl)
            {
                if (c == Ctrl) ControlOutside(i + 1);
                else Err("template_tag_in_markup", "A template tag cannot directly follow a < : it could make an element out of a value.", i);
                i += 1;
            }
            else
            {
                Err("bare_less_than", "A < in text must start a complete tag or end tag inside the same part of the template: write &lt; for a literal less-than sign (a part is the whole template, one {{#if}} branch or one {{#each}} body, so a < at the end of one would join the text after it).", i);
                i++;
            }
        }
        {
            var split = Split.Match(text);
            if (split.Success)
                Err("entity_split", "A character reference (&amp; &lt; &#60; ...) must be complete, with its ; , inside the same part of the template: write &amp; for a literal ampersand next to a {{ }} tag or at the end of a branch.", split.Index);
        }

        var stack = new List<Tok>();
        foreach (var t in tokens)
        {
            if (t.Open)
            {
                if (VoidElements.Contains(t.Name)) continue;
                if (stack.Count >= MaxElementDepth)
                {
                    Err("template_too_deep", $"Elements nest at most {MaxElementDepth} levels.", t.Start);
                    break;
                }
                stack.Add(t);
            }
            else if (VoidElements.Contains(t.Name))
                Err("unbalanced_element", $"</{t.Name}> closes nothing: <{t.Name}> has no end tag.", t.Start);
            else
            {
                var at = -1;
                for (var s = stack.Count - 1; s >= 0; s--)
                    if (stack[s].Name == t.Name)
                    {
                        at = s;
                        break;
                    }
                if (at == -1)
                    Err("unbalanced_element", $"</{t.Name}> closes nothing that was opened in the same part of the template (the whole template, or one {{{{#if}}}} branch, or one {{{{#each}}}} body).", t.Start);
                else
                {
                    var removed = stack.GetRange(at, stack.Count - at);
                    stack.RemoveRange(at, stack.Count - at);
                    foreach (var skipped in removed.Skip(1))
                        if (!OptionalEnd.Contains(skipped.Name))
                            Err("unbalanced_element", $"<{skipped.Name}> is not closed before </{t.Name}>.", skipped.Start);
                }
            }
        }
        foreach (var left in stack)
            if (!OptionalEnd.Contains(left.Name))
                Err("unbalanced_element", $"<{left.Name}> is never closed in the same part of the template (the whole template, or one {{{{#if}}}} branch, or one {{{{#each}}}} body).", left.Start);
        return (errors, tokens);
    }

    // ---------------------------------------------------------------- compile

    private sealed class Seg
    {
        public int Start;
        public int Idx;
        public Node? Node;
        public int Line;
    }

    private sealed class RunPlace
    {
        public List<string> Stack = [];
        public bool AtRoot;
    }

    private static readonly Regex TextBetween = new("[^ \\t\\n\\f\\r\\u0001]", Opt);

    /// <summary>
    /// Parses and checks (fields and HTML) a template, as the engine's <c>compileTemplate</c> does. <paramref name="hasFile"/> says whether the package has a file
    /// (<c>assets/x.svg</c>); null: not checked. <see cref="SiteTemplateCompileResult.Compiled"/> is false when there are errors.
    /// </summary>
    public static SiteTemplateCompileResult Compile(string source, IReadOnlyList<SiteField> fields, bool container, Func<string, bool>? hasFile)
    {
        static SiteTemplateCompileResult Failed(string code, string message, int line) => new(false, [new SiteTemplateIssue(code, message, line)], []);
        if (source.Length > MaxTemplateBytes || Encoding.UTF8.GetByteCount(source) > MaxTemplateBytes)
            return Failed("template_too_large", $"A template has at most {MaxTemplateBytes / 1024} KB.", 1);
        var bad = BadChars.Match(source);
        if (bad.Success) return Failed("invalid_character", "The template holds a control character.", LineAt(source, bad.Index));
        var parsed = Parse(source);
        var errors = new List<SiteTemplateIssue>(parsed.Errors);
        var warnings = new List<SiteTemplateIssue>();
        var o = new Out { Errors = errors };
        CheckFields(parsed.Nodes, fields, false, container, hasFile, o);

        var ids = new IdSink();
        void CheckRun(List<Node> nodes, bool inEach, RunPlace where)
        {
            var baseStack = where.Stack;
            var offsets = new Dictionary<Node, int>(ReferenceEqualityComparer.Instance);
            var sb = new StringBuilder();
            var phs = new List<PhEntry>();
            var segs = new List<Seg>();
            for (var idx = 0; idx < nodes.Count; idx++)
            {
                var node = nodes[idx];
                offsets[node] = sb.Length;
                if (node.T == "text")
                {
                    segs.Add(new Seg { Start = sb.Length, Idx = idx, Node = node, Line = node.Line });
                    sb.Append(node.Text);
                }
                else
                {
                    segs.Add(new Seg { Start = sb.Length, Idx = idx, Node = null, Line = node.Line });
                    if (node.T is "if" or "each") sb.Append(Ctrl);
                    else
                    {
                        phs.Add(new PhEntry { Node = node });
                        sb.Append(Ph);
                    }
                }
            }
            var text = sb.ToString();
            Seg SegAt(int offset)
            {
                var lo = 0;
                var hi = segs.Count - 1;
                while (lo < hi)
                {
                    var mid = (lo + hi + 1) >> 1;
                    if (segs[mid].Start <= offset) lo = mid;
                    else hi = mid - 1;
                }
                return segs[lo];
            }
            int LineOf(int offset)
            {
                if (segs.Count == 0) return 1;
                var seg = SegAt(offset);
                return seg.Node != null ? seg.Line + CountNewlines(text, seg.Start, Math.Min(offset, seg.Start + seg.Node.Text.Length)) : seg.Line;
            }
            var html = CheckHtml(text, phs, LineOf, ids);
            errors.AddRange(html.Errors);
            var parentOf = new Dictionary<Node, RunPlace>(ReferenceEqualityComparer.Instance);
            if (html.Errors.Count == 0)
            {
                var probes = nodes.Where(nd => nd.T is "children" or "if" or "each" || (nd.T == "var" && nd.Helper is "md" or "button")).ToList();
                var stack = new List<string>(baseStack);
                var root = baseStack.Count;
                var ti = 0;
                var prevEnd = 0;
                int SvgOpen() => stack.Count(x => x == "svg");
                string Top() => stack.Count > 0 ? stack[^1] : "";
                void Sweep(int upTo)
                {
                    while (ti < html.Tokens.Count && html.Tokens[ti].Start < upTo)
                    {
                        var t = html.Tokens[ti++];
                        var between = text.Substring(prevEnd, Math.Max(0, t.Start - prevEnd));
                        prevEnd = t.End;
                        var ci = between.IndexOf(Ctrl);
                        var cleaned = ci >= 0 ? between.Remove(ci, 1) : between;
                        if (TableContext.ContainsKey(Top()) && SvgOpen() == 0 && TextBetween.IsMatch(cleaned))
                            errors.Add(new("html_content_model", $"Text or a value inside <{Top()}> is moved out of the table by the HTML parser: only rows and cells stand there.", LineOf(t.Start)));
                        if (t.Open)
                        {
                            var rootNeedsParent = stack.Count == root && where.AtRoot && RootNeedsParent.Contains(t.Name);
                            if (rootNeedsParent)
                                errors.Add(new("root_needs_parent", $"<{t.Name}> cannot be the outermost element of a block: it needs a parent of its own (a list, a table, a select). Wrap it in a <ul>, <table> or <div>.", LineOf(t.Start)));
                            else
                            {
                                var problem = ParserProblem(t.Name, stack, SvgOpen());
                                if (problem != null)
                                    errors.Add(new("html_content_model", $"{problem}. Write the markup the way the HTML parser keeps it.", LineOf(t.Start)));
                            }
                            if (!VoidElements.Contains(t.Name)) stack.Add(t.Name);
                        }
                        else
                        {
                            var at = stack.LastIndexOf(t.Name);
                            if (at >= root) stack.RemoveRange(at, stack.Count - at);
                        }
                    }
                }
                foreach (var nd in probes)
                {
                    Sweep(offsets.TryGetValue(nd, out var off) ? off : 0);
                    var atRoot = where.AtRoot && stack.Count == root;
                    var parent = atRoot ? null : Top();
                    parentOf[nd] = new RunPlace { Stack = [.. stack], AtRoot = atRoot };
                    var isButton = nd.T == "var" && nd.Helper == "button";
                    var isMd = nd.T == "var" && nd.Helper == "md";
                    if (nd.T == "children" && parent != null && !ChildrenParents.Contains(parent))
                        errors.Add(new("children_in_restricted_element", $"{{{{children}}}} cannot stand directly inside <{parent}>: the HTML parser would move the child blocks out of it. Put it in a <div>, <section>, <article>, <li>, <td>, <figure>, <main>, <aside>, <header>, <footer>, <nav>, <fieldset>, <details> or <blockquote>.", nd.Line));
                    else if (nd.T == "var" && isButton && parent != null && (MarkdownBadParents.Contains(parent) || ButtonBadParents.Contains(parent)))
                        errors.Add(new("button_in_restricted_element", $"{{{{button {nd.Name}}}}} writes a small form, which cannot stand inside <{parent}>: put it in a <div>, <li>, <td> or <section>.", nd.Line));
                    else if (nd.T == "var" && isButton && stack.Any(e => ButtonBadAncestors.Contains(e)))
                        errors.Add(new("button_in_restricted_element", $"{{{{button {nd.Name}}}}} writes a small form, which cannot stand inside <{stack.First(e => ButtonBadAncestors.Contains(e))}>, at any depth: put it where a form may stand.", nd.Line));
                    else if (nd.T == "var" && isMd && parent != null && MarkdownBadParents.Contains(parent))
                        errors.Add(new("markdown_in_restricted_element", $"{{{{md {nd.Name}}}}} writes paragraphs, lists and headings, which cannot stand directly inside <{parent}>: put it in a <div> or <section>.", nd.Line));
                    else if (nd.T == "children" || isButton || isMd)
                    {
                        var problem = ParserProblem(isButton ? "form" : isMd ? "p" : "div", stack, SvgOpen());
                        if (problem != null)
                        {
                            var label = nd.T == "children" ? "{{children}}" : $"{{{{{(isButton ? "button" : "md")} {(nd.T == "var" ? nd.Name : "")}}}}}";
                            errors.Add(new("html_content_model", $"{label} stands where {problem}. Put it where its output may stand.", nd.Line));
                        }
                    }
                }
                Sweep(int.MaxValue);
            }
            foreach (var node in nodes)
            {
                if (node.T == "if")
                {
                    CheckRun(node.Then, inEach, parentOf.GetValueOrDefault(node) ?? where);
                    CheckRun(node.Else, inEach, parentOf.GetValueOrDefault(node) ?? where);
                }
                else if (node.T == "each") CheckRun(node.Body, true, parentOf.GetValueOrDefault(node) ?? where);
            }
        }
        if (errors.All(e => e.Code is not ("template_syntax" or "template_unbalanced" or "template_raw_output")))
        {
            CheckRun(parsed.Nodes, false, new RunPlace { Stack = ["div"], AtRoot = true });
            foreach (var r in ids.Refs)
                if (!ids.Defs.Contains(r.Key) && errors.Count < 100)
                    errors.Add(new("id_reference_undefined", $"{r.Attr} points at \"{Slice(r.Key.Replace("\uE100", ""), 30)}\", which no id of this template defines: a block may only refer to its own elements (a theme could aim a label at a control of the site's own forms).", r.Line));
        }
        if (container && o.Children == 0 && errors.Count == 0)
            warnings.Add(new("children_unused", "The block is a container but the template has no {{children}}: its child blocks are never shown.", 1));
        var sorted = errors.OrderBy(e => e.Line).ToList();
        if (sorted.Count > 0) return new SiteTemplateCompileResult(false, sorted.Take(50).ToList(), warnings);
        return new SiteTemplateCompileResult(true, sorted, warnings);
    }
}
