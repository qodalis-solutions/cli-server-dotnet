using System.Text.Json.Nodes;
using Qodalis.Cli.Abstractions.Flows;
using Qodalis.Cli.Plugin.Flows;

namespace Qodalis.Cli.Tests;

/// <summary>The step types and contexts the second set of vectors (validation, YAML) registers besides the built-in ones.</summary>
public static class FlowsVectorSteps
{
    public const string Validation2 = "2026-12-24-flows-validation-vectors-2.json";
    public const string Yaml2 = "2026-12-24-flows-yaml-vectors-2.json";

    /// <summary>The step <c>human.task</c> of the harness: its ports are its outcome names (default approve and reject), plus <c>timeout</c> when <c>due</c> is set. Its settings are not checked (part 3c adds the real type).</summary>
    public static FlowStepType HumanTask() => new()
    {
        Type = "human.task", Title = "Task", Group = "human", Ports = ["approve", "reject"],
        ConfigSchema = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
        PortsOf = config =>
        {
            var names = config["outcomes"] is JsonArray list && list.Count > 0
                ? list.Select(o => (o as JsonObject)?["name"]?.GetValue<string>()).OfType<string>().ToList()
                : ["approve", "reject"];
            if (config["due"] != null) names.Add("timeout");
            return names;
        },
    };

    private static void AddSteps(FlowStepRegistry registry, JsonArray steps, string plugin)
    {
        foreach (var step in steps)
        {
            var s = (JsonObject)step!;
            var available = s["available"] is { } a ? (bool)a : (bool?)null;
            registry.Register(new FlowStepType
            {
                Type = (string)s["type"]!, Title = (string)s["title"]!, Group = (string)s["group"]!,
                Ports = ((JsonArray)s["ports"]!).Select(p => (string)p!).ToList(),
                ConfigSchema = (JsonObject)s["configSchema"]!.DeepClone(),
                RequiredPermissions = (s["requiredPermissions"] as JsonArray)?.Select(p => (string)p!).ToList() ?? [],
                Available = available == null ? null : () => available.Value,
            }, plugin == "" ? ((string)s["type"]!).Split('.')[0] : plugin);
        }
    }

    /// <summary>The registry of a second vector file: the built-in types, the steps of the first file of the same kind, then those of the second, and <c>human.task</c>.</summary>
    public static FlowStepRegistry Registry(string first, string second)
    {
        var registry = new FlowStepRegistry();
        FlowBuiltInSteps.Register(registry);
        AddSteps(registry, (JsonArray)FlowVectors.Load(first)["steps"]!, "demo");
        if (FlowVectors.Load(second)["steps"] is JsonArray more) AddSteps(registry, more, "demo");
        registry.Register(HumanTask(), "human");
        return registry;
    }

    /// <summary>The permissions of a second vector file: those of the first, and the second's own (<c>permissions</c> or <c>extraPermissions</c>).</summary>
    public static HashSet<string> Permissions(string first, string second)
    {
        var all = ((JsonArray)FlowVectors.Load(first)["permissions"]!).Select(p => (string)p!).ToHashSet();
        var file = FlowVectors.Load(second);
        foreach (var key in new[] { "permissions", "extraPermissions" })
            if (file[key] is JsonArray more) foreach (var p in more) all.Add((string)p!);
        return all;
    }
}
