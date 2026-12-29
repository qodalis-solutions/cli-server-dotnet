using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions.Flows;
using Qodalis.Server.Plugin.Flows;

namespace Qodalis.Server.Tests;

/// <summary>The step types and contexts the second set of vectors (validation, YAML) registers besides the built-in ones.</summary>
public static class FlowsVectorSteps
{
    public const string Validation2 = "2026-12-24-flows-validation-vectors-2.json";
    public const string Yaml2 = "2026-12-24-flows-yaml-vectors-2.json";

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
        registry.Register(FlowTaskStep.Create(), "flows");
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
