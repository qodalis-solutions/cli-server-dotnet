// A copy of plugins/messaging/MessagingTemplate.cs (the reports plugin must not require the optional messaging plugin); a test keeps both identical.
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>A template that does not compile: <see cref="Position"/> is the 0-based index of the <c>{{</c> of the offending tag.</summary>
public sealed class TemplateSyntaxException(string message, int position) : Exception($"{message} (at {position})")
{
    public int Position { get; } = position;
    public string Reason { get; } = message;
}

/// <summary>
/// The template renderer of the messaging plugin: <c>{{ name }}</c>, <c>{{ a.b }}</c>, <c>{{{ raw }}}</c>, <c>{{#if x}}…{{else}}…{{/if}}</c>,
/// <c>{{#each xs}}…{{ this.y }}…{{/each}}</c> and the filters <c>number:2</c>, <c>date:'yyyy-MM-dd'</c>, <c>upper</c>, <c>lower</c>. No code
/// runs. The same syntax and results as the Node and Python servers (the shared vectors file pins them).
/// </summary>
public sealed partial class ReportsTemplate
{
    private abstract record Node;
    private sealed record TextNode(string Value) : Node;
    private sealed record VarNode(string Path, bool Raw, string? Filter, string? Arg) : Node;
    private sealed record IfNode(string Path, List<Node> Yes, List<Node> No) : Node;
    private sealed record EachNode(string Path, List<Node> Body) : Node;

    private static readonly string[] Filters = ["number", "date", "upper", "lower"];

    [GeneratedRegex(@"^([A-Za-z_]\w*(\.[A-Za-z_]\w*)*|this(\.[A-Za-z_]\w*)*)$", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();

    [GeneratedRegex(@"^#(\w+)\s+(.+)$", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex BlockPattern();

    private readonly List<Node> _nodes;

    private ReportsTemplate(List<Node> nodes) => _nodes = nodes;

    // ---------------------------------------------------------------- compile

    private static VarNode ParseVar(string inner, bool raw, int pos)
    {
        var bar = inner.IndexOf('|');
        var path = (bar < 0 ? inner : inner[..bar]).Trim();
        if (!PathPattern().IsMatch(path)) throw new TemplateSyntaxException($"invalid expression \"{path}\"", pos);
        if (bar < 0) return new VarNode(path, raw, null, null);
        var spec = inner[(bar + 1)..].Trim();
        var colon = spec.IndexOf(':');
        var name = (colon < 0 ? spec : spec[..colon]).Trim();
        if (!Filters.Contains(name)) throw new TemplateSyntaxException($"unknown filter \"{name}\"", pos);
        string? arg = null;
        if (colon >= 0)
        {
            var a = spec[(colon + 1)..].Trim();
            if (a.Length >= 2 && ((a[0] == '\'' && a[^1] == '\'') || (a[0] == '"' && a[^1] == '"'))) arg = a[1..^1];
            else if (Regex.IsMatch(a, @"^-?\d+$")) arg = a;
            else throw new TemplateSyntaxException($"invalid filter argument \"{a}\"", pos);
            // a number argument is told from a quoted text by being unquoted
            if (!(a[0] is '\'' or '"')) arg = "#" + arg;
        }
        var isNumberArg = arg != null && arg.StartsWith('#');
        if (name == "number" && (!isNumberArg || !int.TryParse(arg![1..], out var decimals) || decimals is < 0 or > 20))
            throw new TemplateSyntaxException("the number filter needs a number of decimals (0-20)", pos);
        if (name == "date" && (arg == null || isNumberArg)) throw new TemplateSyntaxException("the date filter needs a format, for example date:'yyyy-MM-dd'", pos);
        if (name is "upper" or "lower" && arg != null) throw new TemplateSyntaxException($"the {name} filter takes no argument", pos);
        return new VarNode(path, raw, name, isNumberArg ? arg![1..] : arg);
    }

    private sealed class Frame
    {
        public required string Kind { get; init; }
        public required int Pos { get; init; }
        public required Node Node { get; init; }
        public required List<Node> Parent { get; init; }
        public bool InElse { get; set; }
    }

    /// <summary>Compiles a template; throws <see cref="TemplateSyntaxException"/> with the position of the offending tag.</summary>
    public static ReportsTemplate Compile(string source)
    {
        var root = new List<Node>();
        var stack = new Stack<Frame>();
        var current = root;
        var i = 0;
        void Text(string value)
        {
            if (value.Length > 0) current.Add(new TextNode(value));
        }
        while (i < source.Length)
        {
            var open = source.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0)
            {
                Text(source[i..]);
                break;
            }
            Text(source[i..open]);
            var triple = string.CompareOrdinal(source, open, "{{{", 0, 3) == 0;
            var tagStart = open + (triple ? 3 : 2);
            var close = source.IndexOf(triple ? "}}}" : "}}", tagStart, StringComparison.Ordinal);
            if (close < 0) throw new TemplateSyntaxException("unclosed tag", open);
            var inner = source[tagStart..close].Trim();
            i = close + (triple ? 3 : 2);
            if (!triple && inner.StartsWith('#'))
            {
                var m = BlockPattern().Match(inner);
                var kind = m.Success ? m.Groups[1].Value : null;
                if (!m.Success || kind is not ("if" or "each")) throw new TemplateSyntaxException($"unknown block \"{inner}\"", open);
                var path = m.Groups[2].Value.Trim();
                if (!PathPattern().IsMatch(path)) throw new TemplateSyntaxException($"invalid expression \"{path}\"", open);
                Node node = kind == "if" ? new IfNode(path, [], []) : new EachNode(path, []);
                current.Add(node);
                var list = node is IfNode f ? f.Yes : ((EachNode)node).Body;
                if (stack.Count >= MaxDepth) throw new TemplateSyntaxException($"blocks are nested deeper than {MaxDepth}", open);
                stack.Push(new Frame { Kind = kind!, Pos = open, Node = node, Parent = current });
                current = list;
            }
            else if (!triple && inner == "else")
            {
                if (!stack.TryPeek(out var top) || top.Kind != "if" || top.InElse) throw new TemplateSyntaxException("{{else}} outside {{#if}}", open);
                top.InElse = true;
                current = ((IfNode)top.Node).No;
            }
            else if (!triple && inner.StartsWith('/'))
            {
                var name = inner[1..].Trim();
                if (!stack.TryPeek(out var top)) throw new TemplateSyntaxException($"unexpected {{{{/{name}}}}}", open);
                if (top.Kind != name) throw new TemplateSyntaxException($"{{{{/{name}}}}} closes {{{{#{top.Kind}}}}}", open);
                stack.Pop();
                current = top.Parent;
            }
            else
            {
                current.Add(ParseVar(inner, triple, open));
            }
        }
        if (stack.TryPeek(out var unclosed)) throw new TemplateSyntaxException($"unclosed {{{{#{unclosed.Kind}}}}}", unclosed.Pos);
        return new ReportsTemplate(root);
    }

    /// <summary>1-based line and column of a 0-based <paramref name="position"/> in <paramref name="source"/>.</summary>
    public static (int Line, int Column) LineColumn(string source, int position)
    {
        var line = 1;
        var lastBreak = -1;
        for (var i = 0; i < Math.Min(position, source.Length); i++)
        {
            if (source[i] != '\n') continue;
            line++;
            lastBreak = i;
        }
        return (line, position - lastBreak);
    }

    // ---------------------------------------------------------------- render

    private readonly record struct Scope(JsonNode? Item);

    /// <summary>Renders <paramref name="template"/> with <paramref name="data"/>; <paramref name="html"/> escapes <c>{{ }}</c> output.</summary>
    public static string Render(string template, JsonNode? data, bool html = false, string? timeZone = null) => Compile(template).Render(data, html, timeZone);

    /// <summary>Limits of one template: nesting depth, loop iterations per render, output size.</summary>
    public const int MaxDepth = 20, MaxIterations = 10_000, MaxOutput = 1_048_576;

    private sealed class Budget
    {
        public int Iterations;
        public TimeZoneInfo Zone = TimeZoneInfo.Utc;
    }

    /// <summary>The zone the <c>date</c> filter shows: an IANA id; null, empty or unknown is UTC.</summary>
    private static TimeZoneInfo ZoneOf(string? id)
    {
        if (string.IsNullOrEmpty(id)) return TimeZoneInfo.Utc;
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(id);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return TimeZoneInfo.Utc;
        }
    }

    public string Render(JsonNode? data, bool html = false, string? timeZone = null)
    {
        var output = new StringBuilder();
        Run(_nodes, data as JsonObject ?? [], [], html, output, new Budget { Zone = ZoneOf(timeZone) });
        return output.ToString();
    }

    private static JsonNode? Walk(JsonNode? start, string[] parts, int from)
    {
        var value = start;
        for (var n = from; n < parts.Length; n++)
        {
            if (value is not JsonObject obj || !obj.TryGetPropertyValue(parts[n], out value)) return null;
        }
        return value;
    }

    private static JsonNode? Resolve(string path, JsonObject root, List<Scope> scopes)
    {
        var parts = path.Split('.');
        if (parts[0] == "this") return scopes.Count > 0 ? Walk(scopes[^1].Item, parts, 1) : null;
        // Inside each: the item first (when it is an object that has the name), then the outer items, then the data
        for (var s = scopes.Count - 1; s >= 0; s--)
            if (scopes[s].Item is JsonObject item && item.ContainsKey(parts[0])) return Walk(item[parts[0]], parts, 1);
        return root.ContainsKey(parts[0]) ? Walk(root[parts[0]], parts, 1) : null;
    }

    private static bool Truthy(JsonNode? v) => v switch
    {
        null => false,
        JsonArray a => a.Count > 0,
        JsonValue value => value.TryGetValue<bool>(out var b) ? b
            : value.TryGetValue<string>(out var s) ? s.Length > 0
            : !(value.TryGetValue<double>(out var d) && d == 0),
        _ => true,
    };

    internal static string Stringify(JsonNode? v)
    {
        switch (v)
        {
            case null:
                return "";
            case JsonValue value:
                if (value.TryGetValue<string>(out var s)) return s;
                if (value.TryGetValue<bool>(out var b)) return b ? "true" : "false";
                if (value.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
                if (value.TryGetValue<double>(out var d)) return d.ToString("R", CultureInfo.InvariantCulture);
                return value.ToJsonString();
            default:
                return v.ToJsonString();
        }
    }

    private static bool TryNumber(JsonNode? v, out decimal number)
    {
        number = 0;
        if (v is not JsonValue value) return false;
        if (value.TryGetValue<decimal>(out number)) return true;
        if (value.TryGetValue<double>(out var d) && double.IsFinite(d) && Math.Abs(d) < 7.9e27)
        {
            // decimal semantics: the shortest text that round-trips the double, read as a decimal
            return decimal.TryParse(d.ToString("R", CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }
        return value.TryGetValue<string>(out var s) && s.Trim().Length > 0 && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    private static string FormatNumber(JsonNode? v, int decimals) =>
        TryNumber(v, out var n) ? Math.Round(n, decimals, MidpointRounding.AwayFromZero).ToString("F" + decimals, CultureInfo.InvariantCulture) : Stringify(v);

    private static string FormatDate(JsonNode? v, string format, TimeZoneInfo zone)
    {
        DateTimeOffset date;
        if (v is JsonValue value && value.TryGetValue<string>(out var s))
        {
            if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out date)) return Stringify(v);
        }
        else if (v is JsonValue number && number.TryGetValue<long>(out var ms)) date = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        else return Stringify(v);
        date = TimeZoneInfo.ConvertTime(date, zone);
        return Regex.Replace(format, "yyyy|MM|dd|HH|mm|ss", t => t.Value switch
        {
            "yyyy" => date.Year.ToString("D4", CultureInfo.InvariantCulture),
            "MM" => date.Month.ToString("D2", CultureInfo.InvariantCulture),
            "dd" => date.Day.ToString("D2", CultureInfo.InvariantCulture),
            "HH" => date.Hour.ToString("D2", CultureInfo.InvariantCulture),
            "mm" => date.Minute.ToString("D2", CultureInfo.InvariantCulture),
            _ => date.Second.ToString("D2", CultureInfo.InvariantCulture),
        });
    }

    private static string Escape(string s)
    {
        if (s.AsSpan().IndexOfAny("&<>\"'") < 0) return s;
        var sb = new StringBuilder(s.Length + 16);
        foreach (var c in s)
            sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", '\'' => "&#39;", _ => c.ToString() });
        return sb.ToString();
    }

    private static void Run(List<Node> nodes, JsonObject root, List<Scope> scopes, bool html, StringBuilder output, Budget budget)
    {
        foreach (var node in nodes)
        {
            if (output.Length > MaxOutput) throw new TemplateSyntaxException("the output is larger than 1 MB", 0);
            switch (node)
            {
                case TextNode t:
                    output.Append(t.Value);
                    break;
                case VarNode v:
                {
                    var value = Resolve(v.Path, root, scopes);
                    if (value == null) break;
                    var text = v.Filter switch
                    {
                        "number" => FormatNumber(value, int.Parse(v.Arg!, CultureInfo.InvariantCulture)),
                        "date" => FormatDate(value, v.Arg!, budget.Zone),
                        "upper" => Stringify(value).ToUpperInvariant(),
                        "lower" => Stringify(value).ToLowerInvariant(),
                        _ => Stringify(value),
                    };
                    output.Append(html && !v.Raw ? Escape(text) : text);
                    break;
                }
                case IfNode i:
                    Run(Truthy(Resolve(i.Path, root, scopes)) ? i.Yes : i.No, root, scopes, html, output, budget);
                    break;
                case EachNode e:
                    if (Resolve(e.Path, root, scopes) is JsonArray list)
                        foreach (var item in list)
                        {
                            if (++budget.Iterations > MaxIterations) throw new TemplateSyntaxException($"more than {MaxIterations} loop iterations", 0);
                            Run(e.Body, root, [.. scopes, new Scope(item)], html, output, budget);
                        }
                    break;
            }
        }
    }
}
