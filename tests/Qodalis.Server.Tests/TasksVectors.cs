using System.Reflection;
using System.Text.Json.Nodes;

namespace Qodalis.Server.Tests;

/// <summary>The shared vectors of the tasks plugin (<c>2026-12-26-tasks-vectors.json</c>, a copy of the file the three servers run; never edited here).</summary>
public static class TasksVectors
{
    private static JsonObject? _all;

    public static JsonObject All
    {
        get
        {
            if (_all != null) return _all;
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("tasks-vectors.2026-12-26-tasks-vectors.json")!;
            return _all = JsonNode.Parse(stream)!.AsObject();
        }
    }

    public static JsonNode Section(string name) => All[name]!;

    public static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
