using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>What a debug run was started with, and what the debugger changed since (kept in the run's state as <c>debug</c>): contract 23.3.</summary>
internal sealed class FlowDebugState
{
    /// <summary><c>first</c> or <c>each</c>.</summary>
    public string? Pause { get; set; }

    public List<string> Breakpoints { get; set; } = [];

    /// <summary>Step id to <c>{ port, output? }</c>.</summary>
    public JsonObject Mocks { get; set; } = new();

    /// <summary>After <c>step</c>: pause before the next step too.</summary>
    public bool Stepping { get; set; }

    /// <summary>The step visit the debugger just released (<c>&lt;node&gt;:&lt;visit&gt;</c>): it does not pause there again.</summary>
    public string? Released { get; set; }

    public static FlowDebugState Parse(JsonObject? json) => new()
    {
        Pause = FlowModel.Text(json, "pause"),
        Breakpoints = [.. (json?["breakpoints"] as JsonArray ?? []).Select(b => FlowExpression.ToText(b))],
        Mocks = json?["mocks"] is JsonObject m ? (JsonObject)m.DeepClone() : new JsonObject(),
        Stepping = FlowExpression.IsBool(json?["stepping"], out var s) && s,
        Released = FlowModel.Text(json, "released"),
    };

    public JsonObject ToJson()
    {
        var json = new JsonObject();
        if (Pause != null) json["pause"] = Pause;
        json["breakpoints"] = new JsonArray([.. Breakpoints.Select(b => (JsonNode?)JsonValue.Create(b))]);
        json["mocks"] = Mocks.DeepClone();
        if (Stepping) json["stepping"] = true;
        if (Released != null) json["released"] = Released;
        return json;
    }
}

/// <summary>Contract 23.2: what a debug run records per step, and its limits.</summary>
internal static class FlowTrace
{
    public const int MaxBytes = 64 * 1024;
    public const int MaxEvaluations = 50;
    public const int MaxValueChars = 2000;
    public const int MaxVarsBytes = 16 * 1024;

    /// <summary>A paused debug run is cancelled after this long (<c>debug_timeout</c>).</summary>
    public static readonly TimeSpan PauseTimeout = TimeSpan.FromHours(1);

    private static readonly JsonSerializerOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static JsonObject New() => new() { ["evaluations"] = new JsonArray(), ["mocked"] = false, ["events"] = new JsonArray() };

    private static string Text(JsonNode? node) => node == null ? "null" : node.ToJsonString(Options);

    private static JsonNode? Cut(JsonNode? value)
    {
        var text = Text(value);
        return text.Length <= MaxValueChars ? value?.DeepClone() : JsonValue.Create(text[..MaxValueChars] + "…");
    }

    /// <summary>
    /// Every template or expression of a step's config with the value it rendered to, in the order of the config: a string with <c>{{ }}</c> anywhere, and a string field
    /// the type's schema marks <c>format: expression</c> at the top level.
    /// </summary>
    public static JsonArray Evaluations(JsonNode? raw, JsonNode? rendered, JsonObject? schema, Func<JsonNode?, JsonNode?> mask)
    {
        var output = new JsonArray();
        var properties = schema?["properties"] as JsonObject;
        void Walk(JsonNode? r, JsonNode? v, string path, string? top)
        {
            if (output.Count >= MaxEvaluations) return;
            if (FlowExpression.IsString(r, out var text))
            {
                var expressionField = top != null && top == path && FlowModel.Text(properties?[top] as JsonObject, "format") == "expression";
                if (text.Contains("{{", StringComparison.Ordinal) || expressionField)
                    output.Add(new JsonObject { ["path"] = path, ["source"] = text, ["value"] = Cut(mask(v)) });
            }
            else if (r is JsonArray array)
            {
                for (var i = 0; i < array.Count; i++) Walk(array[i], v is JsonArray va && i < va.Count ? va[i] : null, $"{path}[{i}]", null);
            }
            else if (r is JsonObject obj)
            {
                foreach (var (key, item) in obj) Walk(item, v is JsonObject vo ? vo[key] : null, path.Length > 0 ? $"{path}.{key}" : key, path.Length > 0 ? null : key);
            }
        }
        Walk(raw, rendered, "", null);
        return output;
    }

    /// <summary>The trace as saved: the whole at 64 KB (evaluations, then events, are dropped from the end), <c>truncated</c> set when something was cut.</summary>
    public static JsonObject Seal(JsonObject trace)
    {
        var sealedTrace = (JsonObject)trace.DeepClone();
        while (Encoding.UTF8.GetByteCount(Text(sealedTrace)) > MaxBytes && ((sealedTrace["evaluations"] as JsonArray)?.Count > 0 || (sealedTrace["events"] as JsonArray)?.Count > 1))
        {
            if (sealedTrace["evaluations"] is JsonArray { Count: > 0 } evaluations)
            {
                var keep = evaluations.Count / 2;
                var kept = evaluations.Take(keep).Select(e => e!.DeepClone()).ToList();
                sealedTrace["evaluations"] = new JsonArray([.. kept]);
            }
            else if (sealedTrace["events"] is JsonArray events)
            {
                var keep = events.Count / 2 + 1;
                sealedTrace["events"] = new JsonArray([.. events.Take(keep).Select(e => e!.DeepClone())]);
            }
            sealedTrace["truncated"] = true;
        }
        return sealedTrace;
    }

    /// <summary>The variables as a step saw them: cut at 16 KB (<c>{ truncated: true }</c>), secrets masked.</summary>
    public static JsonNode Vars(JsonObject vars, Func<JsonNode?, JsonNode?> mask)
    {
        var text = Text(vars);
        return Encoding.UTF8.GetByteCount(text) > MaxVarsBytes ? new JsonObject { ["truncated"] = true } : mask(JsonNode.Parse(text))!;
    }
}
