using System.Text;
using System.Text.Json.Nodes;
using Qodalis.Cli.Expressions;

namespace Qodalis.Cli.Plugin.Flows.Yaml;

/// <summary>A flow as the writer takes it: the stored shape (the definition in canonical form).</summary>
public sealed record FlowYamlInput(string Name, string Title, string? Description, bool? Enabled, JsonObject Definition);

/// <summary>
/// The server's own YAML writer, not a library's, so every server produces the same bytes (contract section 8, "Writing"). Several flows are several
/// documents separated by <c>---</c>. The registry gives the order of a type's settings (its schema's); without it they are written by UTF-16 code units.
/// </summary>
public static class FlowYamlWriter
{
    /// <summary>An ordered map the writer builds for the keys it orders itself.</summary>
    private sealed class Ordered : List<(string Key, object? Value)>
    {
        public void Set(string key, object? value) => Add((key, value));
    }

    private static bool IsMapLike(object? v) => v is Ordered or JsonObject;
    private static bool IsListLike(object? v) => v is JsonArray or List<object?>;

    private static List<(string Key, object? Value)> EntriesOf(object v) => v switch
    {
        Ordered o => [.. o],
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

    private static string ScalarText(object? value, bool inFlow = false)
    {
        switch (value)
        {
            case null: return "null";
            case bool b: return b ? "true" : "false";
            case string s0: return Quote(s0, inFlow);
            case int or long or short or byte: return Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!;
            case double d: return double.IsFinite(d) ? CliJavaScript_NumberToString(d) : "null";
            case JsonNode node:
                if (FlowExpression.IsBool(node, out var bb)) return bb ? "true" : "false";
                if (FlowExpression.IsNumber(node, out var n)) return double.IsFinite(n) ? CliJavaScript_NumberToString(n) : "null";
                if (FlowExpression.IsString(node, out var s)) return Quote(s, inFlow);
                return "null";
            default: return Quote(value.ToString() ?? "", inFlow);
        }
    }

    private static string CliJavaScript_NumberToString(double d) => Qodalis.Cli.Abstractions.Helpers.CliJavaScript.NumberToString(d);

    private static string Quote(string s, bool inFlow) => FlowYamlScalars.NeedsQuotes(s, inFlow) ? FlowYamlScalars.DoubleQuoted(s) : s;

    private static string KeyText(string key) => FlowYamlScalars.NeedsQuotes(key) ? FlowYamlScalars.DoubleQuoted(key) : key;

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
        foreach (var c in s) if (c != '\n' && FlowYamlScalars.IsControl(c)) return null;
        var keepsNewline = s.EndsWith('\n');
        var lines = (keepsNewline ? s[..^1] : s).Split('\n');
        foreach (var line in lines) if (line.StartsWith(' ') || (line.Length > 0 && IsJsWhite(line[^1]))) return null;
        return (keepsNewline ? "|" : "|-", [.. lines]);
    }

    // JavaScript's \s
    private static bool IsJsWhite(char c) =>
        c is '\t' or '\n' or '\v' or '\f' or '\r' or ' ' or '\u00a0' or '\u1680' or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff' || (c >= '\u2000' && c <= '\u200a');

    private static void EmitMap(List<(string Key, object? Value)> entries, int indent, List<string> output)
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

    private static void EmitSeq(List<object?> items, int indent, List<string> output)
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

    /// <summary>The config keys of a type in the order of its schema, then the others by UTF-16 code units.</summary>
    private static List<(string Key, object? Value)> OrderedConfig(string type, JsonObject config, FlowStepRegistry? registry, params string[] skip)
    {
        var known = registry?.Get(type)?.ConfigSchema["properties"] is JsonObject props ? props.Select(p => p.Key).ToList() : [];
        var keys = config.Select(p => p.Key).Where(k => !skip.Contains(k)).ToList();
        var first = known.Where(keys.Contains);
        var rest = keys.Where(k => !known.Contains(k)).OrderBy(k => k, StringComparer.Ordinal);
        return [.. first.Concat(rest).Select(k => (k, (object?)config[k]))];
    }

    private static string? Target(JsonArray edges, string from, string port)
    {
        foreach (var e in edges.OfType<JsonObject>())
            if (FlowModel.Text(e, "from") == from && FlowModel.Text(e, "port") == port) return FlowModel.Text(e, "to");
        return null;
    }

    private static Ordered StepMap(JsonObject node, int index, List<JsonObject> steps, JsonArray edges, FlowStepRegistry? registry)
    {
        var id = FlowModel.Text(node, "id") ?? "";
        var type = FlowModel.Text(node, "type") ?? "";
        var m = new Ordered();
        m.Set("id", node["id"]);
        if (node.ContainsKey("name")) m.Set("name", node["name"]);
        m.Set("type", FlowYamlNames.ShortTypeName(type));
        var config = node["config"] as JsonObject ?? new JsonObject();
        var following = index + 1 < steps.Count ? FlowModel.Text(steps[index + 1], "id") : null;
        if (FlowYamlNames.IsBuiltInType(type))
        {
            var skip = type == "control.switch" ? new[] { "cases" } : [];
            foreach (var (k, v) in OrderedConfig(type, config, registry, skip)) m.Set(FlowYamlNames.CamelToSnake(k), v);
        }
        else
        {
            var entries = OrderedConfig(type, config, registry);
            if (entries.Count > 0) m.Set("with", new Ordered { }.Also(o => o.AddRange(entries)));
        }
        if (type == "control.if")
        {
            m.Set("then", Target(edges, id, "true") ?? "end");
            m.Set("else", Target(edges, id, "false") ?? "end");
        }
        else if (type == "control.switch")
        {
            var cases = config["cases"] is JsonArray a ? a.Select(c => FlowExpression.ToText(c)).ToList() : [];
            var map = new Ordered();
            foreach (var key in cases) map.Set(key, Target(edges, id, $"case:{key}") ?? "end");
            m.Set("cases", map);
            m.Set("default", Target(edges, id, "default") ?? "end");
        }
        else if (type is not ("control.end" or "control.fail"))
        {
            var next = Target(edges, id, "out");
            if (next != null)
            {
                if (next != following) m.Set("next", next);
            }
            else if (following != null) m.Set("next", "end");
        }
        var policy = node["policy"] as JsonObject;
        if (policy != null)
        {
            var retry = new Ordered();
            if (policy.ContainsKey("retries")) retry.Set("times", policy["retries"]);
            if (policy.ContainsKey("retryDelay")) retry.Set("delay", policy["retryDelay"]);
            if (policy.ContainsKey("retryStrategy")) retry.Set("strategy", policy["retryStrategy"]);
            if (retry.Count > 0) m.Set("retry", retry);
            if (policy.ContainsKey("timeout")) m.Set("timeout", policy["timeout"]);
        }
        if (type is not ("control.end" or "control.fail"))
        {
            var errorTarget = Target(edges, id, "error");
            var onError = policy != null ? FlowModel.Text(policy, "onError") : null;
            if (onError is "continue" or "fail") m.Set("on_error", onError);
            else if (errorTarget != null) m.Set("on_error", errorTarget);
        }
        return m;
    }

    private static T Also<T>(this T value, Action<T> action)
    {
        action(value);
        return value;
    }

    private static Ordered TriggerMap(JsonObject node, string? firstStep, JsonArray edges, FlowStepRegistry? registry)
    {
        var type = FlowModel.Text(node, "type") ?? "";
        var m = new Ordered();
        m.Set("type", FlowYamlNames.ShortTypeName(type));
        if (node.ContainsKey("name")) m.Set("name", node["name"]);
        foreach (var (k, v) in OrderedConfig(type, node["config"] as JsonObject ?? new JsonObject(), registry)) m.Set(FlowYamlNames.CamelToSnake(k), v);
        var next = Target(edges, FlowModel.Text(node, "id") ?? "", "out");
        if (next != null)
        {
            if (next != firstStep) m.Set("next", next);
        }
        else if (firstStep != null) m.Set("next", "end");
        return m;
    }

    private static Ordered DocumentMap(FlowYamlInput flow, FlowStepRegistry? registry)
    {
        var definition = flow.Definition;
        var doc = new Ordered();
        doc.Set("name", flow.Name);
        doc.Set("title", flow.Title);
        if (!string.IsNullOrEmpty(flow.Description)) doc.Set("description", flow.Description);
        if (flow.Enabled != null) doc.Set("enabled", flow.Enabled.Value);
        if (definition["permissions"] is JsonArray { Count: > 0 } permissions) doc.Set("permissions", permissions);
        if (definition["variables"] is JsonObject { Count: > 0 } variables) doc.Set("variables", variables);
        if (definition["limits"] is JsonObject { Count: > 0 } limits)
        {
            var m = new Ordered();
            if (limits.ContainsKey("maxConcurrentRuns")) m.Set("max_concurrent_runs", limits["maxConcurrentRuns"]);
            if (limits.ContainsKey("overlap")) m.Set("overlap", limits["overlap"]);
            if (limits.ContainsKey("maxQueued")) m.Set("max_queued", limits["maxQueued"]);
            if (m.Count > 0) doc.Set("limits", m);
        }
        var nodes = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var edges = definition["edges"] as JsonArray ?? new JsonArray();
        var trigger = nodes.FirstOrDefault(n => FlowModel.Text(n, "id") == FlowModel.TriggerNodeId);
        var steps = nodes.Where(n => !ReferenceEquals(n, trigger)).ToList();
        if (trigger != null) doc.Set("trigger", TriggerMap(trigger, steps.Count > 0 ? FlowModel.Text(steps[0], "id") : null, edges, registry));
        doc.Set("steps", steps.Select((n, i) => (object?)StepMap(n, i, steps, edges, registry)).ToList());
        var positioned = nodes.Where(n => n["position"] is JsonObject).ToList();
        if (positioned.Count > 0)
        {
            var layout = new Ordered();
            foreach (var n in positioned)
            {
                var p = (JsonObject)n["position"]!;
                layout.Set(FlowModel.Text(n, "id") ?? "", new List<object?> { p["x"], p["y"] });
            }
            doc.Set("layout", layout);
        }
        return doc;
    }

    /// <summary>Writes flows as YAML text (contract section 8, "Writing").</summary>
    public static string Write(IEnumerable<FlowYamlInput> flows, FlowStepRegistry? registry = null)
    {
        var sb = new StringBuilder();
        var first = true;
        foreach (var flow in flows)
        {
            if (!first) sb.Append("---\n");
            first = false;
            var lines = new List<string>();
            EmitMap([.. DocumentMap(flow, registry)], 0, lines);
            sb.Append(string.Join('\n', lines)).Append('\n');
        }
        return sb.ToString();
    }
}
