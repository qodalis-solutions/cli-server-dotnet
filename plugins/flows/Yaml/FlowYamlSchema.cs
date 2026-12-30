using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Plugin.Flows.Yaml;

/// <summary>
/// <c>GET /flows/schema</c>: the JSON Schema (draft 2020-12) of one flow document, built from the step registry as it is now (contract section 8).
/// <c>steps.items</c> is a <c>oneOf</c> with one entry per available step type; the Console uses it for completion.
/// </summary>
public static class FlowYamlSchema
{
    private static JsonObject Target(string description) => new() { ["type"] = "string", ["description"] = description };

    private static JsonObject Duration(string description) => new()
    {
        ["type"] = "string",
        ["description"] = description,
        ["examples"] = new JsonArray("30s", "5m", "1.5h"),
    };

    /// <summary>The settings of a type as properties: the config schema's, with the keys written in snake_case for a built-in type.</summary>
    private static (JsonObject Properties, List<string> Required) SettingsOf(FlowStepCatalogEntry entry, bool snake, params string[] skip)
    {
        var properties = new JsonObject();
        if (entry.ConfigSchema["properties"] is JsonObject source)
            foreach (var (key, value) in source)
                if (!skip.Contains(key)) properties[snake ? FlowYamlNames.CamelToSnake(key) : key] = value?.DeepClone();
        var required = new List<string>();
        if (entry.ConfigSchema["required"] is JsonArray list)
            foreach (var item in list)
                if (item?.GetValue<string>() is { } key && !skip.Contains(key)) required.Add(snake ? FlowYamlNames.CamelToSnake(key) : key);
        return (properties, required);
    }

    private static JsonObject WiringSchema(string type, IReadOnlyList<string>? ports = null)
    {
        var output = new JsonObject();
        foreach (var key in FlowYamlNames.WiringKeys(type, ports))
        {
            switch (key)
            {
                case "next": output["next"] = Target("The step after this one: a step id or end (the following step in the list when left out)"); break;
                case "then": output["then"] = Target("The step when the condition is true: a step id or end"); break;
                case "else": output["else"] = Target("The step when the condition is false: a step id or end"); break;
                case "cases": output["cases"] = Cases(); break;
                case "default": output["default"] = Target("The step when no case matches: a step id or end"); break;
                case "each": output["each"] = Target("The first step of the loop body, which leads back to this step: a step id or end"); break;
                case "done": output["done"] = Target("The step after the last item: a step id or end (the following step in the list when left out)"); break;
                case "on_timeout": output["on_timeout"] = Target("The step when the timeout passes: a step id or end"); break;
                case var other when other.StartsWith("on_", StringComparison.Ordinal) && other != "on_error" && other != "on_timeout":
                    output[other] = Target($"The step when the step leaves by its port {other[3..]}: a step id or end"); break;
                case "on_error": output["on_error"] = new JsonObject { ["type"] = "string", ["description"] = "A step id to go to on error, or continue, or fail" }; break;
            }
        }
        return output;
    }

    private static JsonObject Cases() => new()
    {
        ["type"] = "object",
        ["description"] = "case: step id or end, in order",
        ["additionalProperties"] = new JsonObject { ["type"] = "string" },
    };

    private static JsonObject Retry() => new()
    {
        ["type"] = "object",
        ["additionalProperties"] = false,
        ["properties"] = new JsonObject
        {
            ["times"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 10, ["description"] = "How many times a failed step is tried again" },
            ["delay"] = Duration("The wait before a retry (1s to 1h)"),
            ["strategy"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("fixed", "linear", "exponential") },
        },
    };

    private static JsonObject StepSchema(FlowStepCatalogEntry entry)
    {
        var type = entry.Type;
        var builtIn = FlowYamlNames.IsBuiltInType(type);
        var name = builtIn ? FlowYamlNames.ShortTypeName(type) : type;
        var settings = SettingsOf(entry, builtIn, type == "control.switch" ? ["cases"] : []);
        var properties = new JsonObject
        {
            ["id"] = new JsonObject { ["type"] = "string", ["pattern"] = FlowModel.NodeIdPatternSource, ["description"] = "The step id (not end or trigger)" },
            ["name"] = new JsonObject { ["type"] = "string", ["maxLength"] = FlowModel.MaxNodeNameLength, ["description"] = "A display name" },
            ["lane"] = new JsonObject { ["type"] = "string", ["maxLength"] = 40, ["description"] = "The role that does the step (drawn on one band; no effect on a run)" },
            ["type"] = new JsonObject { ["const"] = name, ["description"] = entry.Description ?? entry.Title },
        };
        var required = new List<string> { "id", "type" };
        if (builtIn)
        {
            foreach (var (key, value) in settings.Properties.ToList())
            {
                settings.Properties.Remove(key);
                properties[key] = value;
            }
            required.AddRange(settings.Required);
        }
        else if (settings.Properties.Count > 0)
        {
            var with = new JsonObject { ["type"] = "object", ["description"] = $"Settings of {type}", ["properties"] = settings.Properties };
            if (settings.Required.Count > 0) with["required"] = new JsonArray([.. settings.Required.Select(r => (JsonNode?)JsonValue.Create(r))]);
            properties["with"] = with;
            if (settings.Required.Count > 0) required.Add("with");
        }
        var wiring = WiringSchema(type, entry.Ports);
        foreach (var (key, value) in wiring.ToList())
        {
            wiring.Remove(key);
            properties.Remove(key);
            properties[key] = value;
        }
        if (type == "control.switch") properties["cases"] = Cases();
        if (type == "human.task")
        {
            // One key per outcome (default approve and reject) and `timeout` (the port taken when `due` passes): a step id or end
            foreach (var key in new[] { "approve", "reject", "timeout" })
                properties[key] = Target(key == "timeout" ? "The step when the task is not completed in time (with due): a step id or end" : $"The step when the outcome is {key} (or the name of any outcome you define): a step id or end");
            return new JsonObject
            {
                ["title"] = entry.Title,
                ["type"] = "object",
                ["additionalProperties"] = Target("The step for an outcome you define: a step id or end"),
                ["required"] = new JsonArray([.. required.Select(r => (JsonNode?)JsonValue.Create(r))]),
                ["properties"] = properties,
            };
        }
        properties["retry"] = Retry();
        properties["timeout"] = Duration("The time limit of one try (1s to 1h)");
        return new JsonObject
        {
            ["title"] = entry.Title,
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray([.. required.Select(r => (JsonNode?)JsonValue.Create(r))]),
            ["properties"] = properties,
        };
    }

    private static JsonObject TriggerSchema(FlowStepCatalogEntry entry)
    {
        var settings = SettingsOf(entry, true);
        var properties = new JsonObject
        {
            ["type"] = new JsonObject { ["const"] = FlowYamlNames.ShortTypeName(entry.Type), ["description"] = entry.Description ?? entry.Title },
            ["name"] = new JsonObject { ["type"] = "string", ["maxLength"] = FlowModel.MaxNodeNameLength },
        };
        foreach (var (key, value) in settings.Properties.ToList())
        {
            settings.Properties.Remove(key);
            properties[key] = value;
        }
        properties["next"] = Target("The first step: a step id or end (the first step in the list when left out)");
        return new JsonObject
        {
            ["title"] = entry.Title,
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray([.. new[] { "type" }.Concat(settings.Required).Select(r => (JsonNode?)JsonValue.Create(r))]),
            ["properties"] = properties,
        };
    }

    /// <summary>The schema of one flow document, built from the registry as it is now.</summary>
    public static JsonObject Build(FlowStepRegistry registry)
    {
        var catalog = registry.Catalog().Where(e => e.Available).ToList();
        var triggers = catalog.Where(e => e.Group == "trigger").ToList();
        var steps = catalog.Where(e => e.Group != "trigger").ToList();
        return new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["$id"] = "https://qodalis.com/schemas/flow.schema.json",
            ["title"] = "Flow",
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = new JsonArray("name", "trigger"),
            ["properties"] = new JsonObject
            {
                ["name"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[a-z][a-z0-9-]{0,59}$", ["description"] = "The flow name" },
                ["title"] = new JsonObject { ["type"] = "string", ["maxLength"] = 200 },
                ["description"] = new JsonObject { ["type"] = "string", ["maxLength"] = 2000 },
                ["enabled"] = new JsonObject { ["type"] = "boolean", ["description"] = "Read by file sources and import" },
                ["permissions"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" }, ["description"] = "The permissions the flow runs with" },
                ["runners"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false, ["description"] = "Who may start the flow by hand (empty: anyone with flows:run); triggers are not checked",
                    ["properties"] = new JsonObject
                    {
                        ["users"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                        ["groups"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
                        ["permission"] = new JsonObject { ["type"] = "string" },
                    },
                },
                ["scope"] = new JsonObject
                {
                    ["type"] = "object", ["additionalProperties"] = false, ["description"] = "What the flow belongs to (a plugin and its id, e.g. a site)", ["required"] = new JsonArray("plugin", "id"),
                    ["properties"] = new JsonObject
                    {
                        ["plugin"] = new JsonObject { ["type"] = "string", ["pattern"] = "^[a-z][a-z0-9-]{0,39}$" },
                        ["id"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 100 },
                    },
                },
                ["variables"] = new JsonObject { ["type"] = "object", ["description"] = "The initial vars" },
                ["limits"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["properties"] = new JsonObject
                    {
                        ["max_concurrent_runs"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100 },
                        ["overlap"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("queue", "skip") },
                        ["max_queued"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 100000 },
                    },
                },
                ["trigger"] = new JsonObject { ["oneOf"] = new JsonArray([.. triggers.Select(t => (JsonNode?)TriggerSchema(t))]) },
                ["steps"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["oneOf"] = new JsonArray([.. steps.Select(s => (JsonNode?)StepSchema(s))]) },
                },
                ["layout"] = new JsonObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "number" }, ["minItems"] = 2, ["maxItems"] = 2 },
                    ["description"] = "Node id: [x, y]",
                },
            },
        };
    }

    private sealed record Cached(string Signature, JsonObject Schema);

    private static readonly ConditionalWeakTable<FlowStepRegistry, Cached> Cache = new();

    /// <summary>The schema and the registry signature it was built for; the same instance until the registry changes (<see cref="FlowStepRegistry.Signature"/>), so an <c>ETag</c> can be derived from the signature.</summary>
    public static (JsonObject Schema, string Signature) Get(FlowStepRegistry registry)
    {
        var signature = registry.Signature();
        lock (Cache)
        {
            if (Cache.TryGetValue(registry, out var hit) && hit.Signature == signature) return (hit.Schema, signature);
            var schema = Build(registry);
            Cache.AddOrUpdate(registry, new Cached(signature, schema));
            return (schema, signature);
        }
    }
}
