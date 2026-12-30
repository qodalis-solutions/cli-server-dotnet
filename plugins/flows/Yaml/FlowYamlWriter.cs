using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Plugin.Flows.Yaml;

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
        return [.. first.Concat(rest).Select(k => (k, k == "cache" ? CacheForYaml(config[k]) : (object?)config[k]))];
    }

    /// <summary>The <c>cache</c> option of a step as written: <c>{ key, ttl_seconds }</c>.</summary>
    private static object? CacheForYaml(JsonNode? value)
    {
        if (value is not JsonObject cache) return value;
        var written = new JsonObject();
        if (cache["key"] != null) written["key"] = cache["key"]!.DeepClone();
        if (cache["ttlSeconds"] != null) written["ttl_seconds"] = cache["ttlSeconds"]!.DeepClone();
        foreach (var (k, v) in cache)
            if (k is not ("key" or "ttlSeconds")) written[k] = v?.DeepClone();
        return written;
    }

    private static string? Target(JsonArray edges, string from, string port)
    {
        foreach (var e in edges.OfType<JsonObject>())
            if (FlowModel.Text(e, "from") == from && FlowModel.Text(e, "port") == port) return FlowModel.Text(e, "to");
        return null;
    }

    /// <summary>An outcome as written: name, title, style, the others by code units, then <c>next</c>.</summary>
    private static YamlOrdered OutcomeMap(JsonObject outcome, string next)
    {
        var m = new YamlOrdered();
        string[] first = ["name", "title", "style"];
        foreach (var k in first) if (outcome[k] != null) m.Set(k, outcome[k]);
        foreach (var k in outcome.Select(p => p.Key).Where(k => !first.Contains(k) && k != "next" && outcome[k] != null).OrderBy(k => k, StringComparer.Ordinal)) m.Set(k, outcome[k]);
        m.Set("next", next);
        return m;
    }

    private static YamlOrdered StepMap(JsonObject node, int index, List<JsonObject> steps, JsonArray edges, FlowStepRegistry? registry)
    {
        var id = FlowModel.Text(node, "id") ?? "";
        var type = FlowModel.Text(node, "type") ?? "";
        var m = new YamlOrdered();
        m.Set("id", node["id"]);
        if (node.ContainsKey("name")) m.Set("name", node["name"]);
        if (node["lane"] != null) m.Set("lane", node["lane"]);
        m.Set("type", FlowYamlNames.ShortTypeName(type));
        var config = node["config"] as JsonObject ?? new JsonObject();
        var following = index + 1 < steps.Count ? FlowModel.Text(steps[index + 1], "id") : null;
        if (FlowYamlNames.IsBuiltInType(type))
        {
            var skip = type == "control.switch" ? new[] { "cases" } : [];
            var taskOutcomes = type == "human.task" && config["outcomes"] is JsonArray { Count: > 0 } written ? written : null;
            foreach (var (k, v) in OrderedConfig(type, config, registry, skip))
            {
                // The wiring of a task is part of each outcome; its place among the settings stays the schema's
                if (taskOutcomes != null && k == "outcomes")
                    m.Set(k, taskOutcomes.Select(o => (object?)OutcomeMap(o as JsonObject ?? new JsonObject(), Target(edges, id, o is JsonObject obj ? FlowModel.Text(obj, "name") ?? "" : "") ?? "end")).ToList());
                else m.Set(FlowYamlNames.CamelToSnake(k), v);
            }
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
        else if (FlowYamlNames.PortKeysOf(type, registry?.Has(type) == true ? registry.Ports(type) : null) is { } keys)
        {
            foreach (var o in keys.Others) m.Set(o.Key, Target(edges, id, o.Port) ?? "end");
            var next = Target(edges, id, keys.PrimaryPort);
            if (next != null)
            {
                if (next != following) m.Set(keys.PrimaryKey, next);
            }
            else if (following != null) m.Set(keys.PrimaryKey, "end");
        }
        else if (type == "human.task")
        {
            var written = config["outcomes"] is JsonArray { Count: > 0 };
            var ports = FlowTasks.Ports(config);
            // The wiring is part of each outcome (written above); the timeout port stays a step key
            if (written) { if (ports.Contains("timeout")) m.Set("timeout", Target(edges, id, "timeout") ?? "end"); }
            else foreach (var port in ports) m.Set(port, Target(edges, id, port) ?? "end");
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
            if (policy.ContainsKey("timeout") && type != "human.task" && type != "control.waitForEvent") m.Set("timeout", policy["timeout"]);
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
        if (node["lane"] != null) m.Set("lane", node["lane"]);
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
        if (definition["runners"] is JsonObject runners && !(FlowActors.FromJson(runners) ?? new FlowActors()).IsEmpty) doc.Set("runners", FlowActorRules.Canonical(runners));
        if (definition["scope"] is JsonObject scope) { var m = new YamlOrdered(); m.Set("plugin", scope["plugin"]); m.Set("id", scope["id"]); doc.Set("scope", m); }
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
