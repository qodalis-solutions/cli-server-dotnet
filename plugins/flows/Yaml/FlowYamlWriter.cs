using System.Text.Json.Nodes;
using Qodalis.Cli.Definitions;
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

    private static YamlOrdered StepMap(JsonObject node, int index, List<JsonObject> steps, JsonArray edges, FlowStepRegistry? registry)
    {
        var id = FlowModel.Text(node, "id") ?? "";
        var type = FlowModel.Text(node, "type") ?? "";
        var m = new YamlOrdered();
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
            if (entries.Count > 0) m.Set("with", new YamlOrdered { }.Also(o => o.AddRange(entries)));
        }
        if (type == "control.if")
        {
            m.Set("then", Target(edges, id, "true") ?? "end");
            m.Set("else", Target(edges, id, "false") ?? "end");
        }
        else if (type == "control.switch")
        {
            var cases = config["cases"] is JsonArray a ? a.Select(c => FlowExpression.ToText(c)).ToList() : [];
            var map = new YamlOrdered();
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
            var retry = new YamlOrdered();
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

    private static YamlOrdered TriggerMap(JsonObject node, string? firstStep, JsonArray edges, FlowStepRegistry? registry)
    {
        var type = FlowModel.Text(node, "type") ?? "";
        var m = new YamlOrdered();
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

    private static YamlOrdered DocumentMap(FlowYamlInput flow, FlowStepRegistry? registry)
    {
        var definition = flow.Definition;
        var doc = new YamlOrdered();
        doc.Set("name", flow.Name);
        doc.Set("title", flow.Title);
        if (!string.IsNullOrEmpty(flow.Description)) doc.Set("description", flow.Description);
        if (flow.Enabled != null) doc.Set("enabled", flow.Enabled.Value);
        if (definition["permissions"] is JsonArray { Count: > 0 } permissions) doc.Set("permissions", permissions);
        if (definition["variables"] is JsonObject { Count: > 0 } variables) doc.Set("variables", variables);
        if (definition["limits"] is JsonObject { Count: > 0 } limits)
        {
            var m = new YamlOrdered();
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
            var layout = new YamlOrdered();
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
    public static string Write(IEnumerable<FlowYamlInput> flows, FlowStepRegistry? registry = null) =>
        YamlWriterCore.WriteDocuments(flows.Select(flow => DocumentMap(flow, registry)));
}
