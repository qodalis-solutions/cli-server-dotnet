using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Definitions;

/// <summary>An ordered map the writer builds for the keys it orders itself.</summary>
public sealed class YamlOrdered : List<(string Key, object? Value)>
{
    public void Set(string key, object? value) => Add((key, value));
}

/// <summary>
/// The writer core shared by the writers of definitions (flows, runtime jobs): the server's own YAML writer, not a library's, so every server produces the same
/// bytes (contract section 8, "Writing"). Maps are written in the order given (a <see cref="JsonObject"/> in ECMAScript key order), lists of scalars in flow style,
/// multi-line texts as literal blocks, other strings double-quoted exactly where <see cref="YamlScalars.NeedsQuotes"/> says.
/// </summary>
public static class YamlWriterCore
{
    public static bool IsMapLike(object? v) => v is YamlOrdered or JsonObject;
    public static bool IsListLike(object? v) => v is JsonArray or List<object?>;

    private static List<(string Key, object? Value)> EntriesOf(object v) => v switch
    {
        YamlOrdered o => [.. o],
        JsonObject j => [.. FlowExpression.OrderedKeys(j).Select(k => (k, (object?)j[k]))],
        _ => [],
    };

    private static List<object?> ItemsOf(object v) => v switch
    {
        JsonArray a => [.. a.Select(x => (object?)x)],
        List<object?> l => l,
        _ => [],
    };

    // A JSON null is a scalar; so is every JsonValue
    private static bool IsScalar(object? v) => !(IsMapLike(v) || IsListLike(v));

    public static string ScalarText(object? value, bool inFlow = false)
    {
        switch (value)
        {
            case null: return "null";
            case bool b: return b ? "true" : "false";
            case string s0: return Quote(s0, inFlow);
            case int or long or short or byte: return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
            case double d: return double.IsFinite(d) ? QdJavaScript_NumberToString(d) : "null";
            case JsonNode node:
                if (FlowExpression.IsBool(node, out var bb)) return bb ? "true" : "false";
                if (FlowExpression.IsNumber(node, out var n)) return double.IsFinite(n) ? QdJavaScript_NumberToString(n) : "null";
                if (FlowExpression.IsString(node, out var s)) return Quote(s, inFlow);
                return "null";
            default: return Quote(value.ToString() ?? "", inFlow);
        }
    }

    private static string QdJavaScript_NumberToString(double d) => Qodalis.Server.Abstractions.Helpers.QdJavaScript.NumberToString(d);

    public static string Quote(string s, bool inFlow) => YamlScalars.NeedsQuotes(s, inFlow) ? YamlScalars.DoubleQuoted(s) : s;

    public static string KeyText(string key) => YamlScalars.NeedsQuotes(key) ? YamlScalars.DoubleQuoted(key) : key;

    private static string? StringOf(object? v) => v switch
    {
        string s => s,
        JsonNode n when FlowExpression.IsString(n, out var s) => s,
        _ => null,
    };

    /// <summary>A string with newlines as a literal block's lines, or null when it has to be double-quoted (rule 6).</summary>
    private static (string Header, List<string> Lines)? LiteralLines(string s)
    {
        if (!s.Contains('\n') || s.StartsWith('\n') || s.EndsWith("\n\n", StringComparison.Ordinal)) return null;
        foreach (var c in s) if (c != '\n' && YamlScalars.IsControl(c)) return null;
        var keepsNewline = s.EndsWith('\n');
        var lines = (keepsNewline ? s[..^1] : s).Split('\n');
        foreach (var line in lines) if (line.StartsWith(' ') || (line.Length > 0 && IsJsWhite(line[^1]))) return null;
        return (keepsNewline ? "|" : "|-", [.. lines]);
    }

    // JavaScript's \s
    private static bool IsJsWhite(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00a0' or '\u1680' or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff' || (c >= '\u2000' && c <= '\u200a');

    public static void EmitMap(List<(string Key, object? Value)> entries, int indent, List<string> output)
    {
        var pad = new string(' ', indent);
        foreach (var (key, value) in entries)
        {
            var k = KeyText(key);
            if (IsMapLike(value))
            {
                var children = EntriesOf(value!);
                if (children.Count == 0) output.Add($"{pad}{k}: {{}}");
                else
                {
                    output.Add($"{pad}{k}:");
                    EmitMap(children, indent + 2, output);
                }
            }
            else if (IsListLike(value))
            {
                var items = ItemsOf(value!);
                if (items.Count == 0) output.Add($"{pad}{k}: []");
                else if (items.All(IsScalar)) output.Add($"{pad}{k}: [{string.Join(", ", items.Select(v => ScalarText(v, true)))}]");
                else
                {
                    output.Add($"{pad}{k}:");
                    EmitSeq(items, indent + 2, output);
                }
            }
            else if (StringOf(value) is { } text && LiteralLines(text) is { } block)
            {
                output.Add($"{pad}{k}: {block.Header}");
                foreach (var line in block.Lines) output.Add(line.Length == 0 ? "" : $"{pad}  {line}");
            }
            else output.Add($"{pad}{k}: {ScalarText(value)}");
        }
    }

    public static void EmitSeq(List<object?> items, int indent, List<string> output)
    {
        var pad = new string(' ', indent);
        foreach (var item in items)
        {
            if (IsMapLike(item))
            {
                var children = EntriesOf(item!);
                if (children.Count == 0)
                {
                    output.Add($"{pad}- {{}}");
                    continue;
                }
                var lines = new List<string>();
                EmitMap(children, indent + 2, lines);
                lines[0] = $"{pad}- {lines[0][(indent + 2)..]}";
                output.AddRange(lines);
            }
            else if (IsListLike(item))
            {
                var inner = ItemsOf(item!);
                if (inner.Count == 0) output.Add($"{pad}- []");
                else if (inner.All(IsScalar)) output.Add($"{pad}- [{string.Join(", ", inner.Select(v => ScalarText(v, true)))}]");
                else
                {
                    var lines = new List<string>();
                    EmitSeq(inner, indent + 2, lines);
                    lines[0] = $"{pad}- {lines[0][(indent + 2)..]}";
                    output.AddRange(lines);
                }
            }
            else output.Add($"{pad}- {ScalarText(item)}");
        }
    }

    /// <summary>Several documents as YAML text separated by <c>---</c>; each map is written with its keys in the order given.</summary>
    public static string WriteDocuments(IEnumerable<YamlOrdered> documents)
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var document in documents)
        {
            if (!first) sb.Append("---\n");
            first = false;
            var lines = new List<string>();
            EmitMap([.. document], 0, lines);
            sb.Append(string.Join('\n', lines)).Append('\n');
        }
        return sb.ToString();
    }
}
