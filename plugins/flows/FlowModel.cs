using Qodalis.Server.Expressions;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.Flows;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>A problem found in a definition (contract section 4): an <c>error</c> makes it invalid, a <c>warning</c> does not.</summary>
public sealed record FlowIssue(string Code, string Message, string Severity = "error", [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? NodeId = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? EdgeId = null, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Field = null)
{
    /// <summary>The issue as the API answers it (members that are not set are left out).</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (NodeId != null) o["nodeId"] = NodeId;
        if (EdgeId != null) o["edgeId"] = EdgeId;
        if (Field != null) o["field"] = Field;
        o["code"] = Code;
        o["message"] = Message;
        o["severity"] = Severity;
        return o;
    }
}

/// <summary>The definition model (contract section 4): constants, durations and the canonical form. Definitions are <see cref="JsonObject"/>s, since a draft may hold anything until it is validated.</summary>
public static class FlowModel
{
    /// <summary>The words the routes of the API (<c>GET /flows/steps</c>, ...) use: no flow is named like one (one list, for the service and the YAML reader).</summary>
    public static readonly IReadOnlyList<string> ReservedFlowNames = ["steps", "runs", "schema", "yaml", "import", "sources", "stats", "actions", "tasks", "hooks", "validate"];

    public const string TriggerNodeId = "trigger";
    public const int MaxNodes = 200;
    public const int MaxEdges = 400;

    /// <summary>The most bytes of a definition as JSON (256 KB).</summary>
    public const int MaxDefinitionBytes = 256 * 1024;

    public const int MaxNodeNameLength = 80;

    public static readonly Regex FlowNamePattern = new(@"^[a-z][a-z0-9-]{0,59}\z", RegexOptions.CultureInvariant);
    /// <summary>The plugin of a scope (<c>site</c>): a letter, then letters, digits and <c>-</c>, at most 40.</summary>
    public static readonly Regex ScopePluginPattern = new(@"^[a-z][a-z0-9-]{0,39}\z", RegexOptions.CultureInvariant);
    /// <summary>The id of a scope: 1 to 100 characters, no white space or control character.</summary>
    public static readonly Regex ScopeIdPattern = new(@"^[^\s\u0000-\u001f\u007f]{1,100}\z", RegexOptions.CultureInvariant);
    public static readonly Regex NodeIdPattern = new(@"^[a-z][a-z0-9_]{0,39}\z", RegexOptions.CultureInvariant);
    public const string NodeIdPatternSource = "^[a-z][a-z0-9_]{0,39}$";

    public const int DefaultRetries = 0;
    public const string DefaultRetryDelay = "30s", DefaultRetryStrategy = "fixed", DefaultTimeoutText = "5m", DefaultHttpTimeout = "30s";
    public const int DefaultMaxConcurrentRuns = 10, DefaultMaxQueued = 1000;
    public const string DefaultOverlap = "queue";

    public static readonly IReadOnlyList<string> RetryStrategies = ["fixed", "linear", "exponential"];
    public static readonly IReadOnlyList<string> OnErrorModes = ["fail", "continue", "branch"];
    public static readonly IReadOnlyList<string> Overlaps = ["queue", "skip"];

    /// <summary>The step's default <c>timeout</c> (a duration text).</summary>
    public static string DefaultTimeout(string type) => type == "action.http" ? DefaultHttpTimeout : DefaultTimeoutText;

    private static readonly Regex Duration = new(@"^([0-9]+(?:\.[0-9]+)?)(ms|s|m|h|d)\z", RegexOptions.CultureInvariant);

    /// <summary><c>90s</c>, <c>5m</c>, <c>1.5h</c> (units ms, s, m, h, d) as milliseconds; null when it is not a duration.</summary>
    public static double? ParseDuration(JsonNode? value) => FlowExpression.IsString(value, out var text) ? ParseDuration(text) : null;

    public static double? ParseDuration(string text)
    {
        var match = Duration.Match(text);
        if (!match.Success) return null;
        var unit = match.Groups[2].Value switch { "ms" => 1d, "s" => 1000d, "m" => 60_000d, "h" => 3_600_000d, _ => 86_400_000d };
        var result = double.Parse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture) * unit;
        return double.IsFinite(result) ? result : null;
    }

    internal static string? Text(JsonNode? node, string key) => node is JsonObject o && o[key] is { } v && FlowExpression.IsString(v, out var s) ? s : null;

    internal static bool IsTriggerType(FlowStepRegistry registry, string? type) => type != null && registry.Get(type)?.Group == "trigger";

    /// <summary>
    /// The definition in canonical form (what the server stores): the trigger node first, the other nodes as given; edges ordered by the position of
    /// their <c>from</c> node, then by the order of its ports (<c>out</c>, <c>true</c>, <c>false</c>, the <c>case:</c> ports in the order of <c>cases</c>,
    /// <c>default</c>, <c>error</c>), with the ids <c>e1</c>, <c>e2</c>, ...; defaults are not written; <c>config</c> and <c>edges</c> are always there.
    /// Config values are kept as written. Does not change its input; canonicalizing a canonical definition changes nothing.
    /// </summary>
    public static JsonObject Canonicalize(JsonObject definition, FlowStepRegistry registry)
    {
        var given = (definition["nodes"] as JsonArray)?.OfType<JsonObject>().Select(n => (JsonObject)n.DeepClone()).ToList() ?? [];
        var edges = (definition["edges"] as JsonArray)?.OfType<JsonObject>().Select(e => (JsonObject)e.DeepClone()).ToList() ?? [];

        var firstTrigger = given.FindIndex(n => IsTriggerType(registry, Text(n, "type")));
        var triggerIndex = firstTrigger >= 0 ? firstTrigger : given.FindIndex(n => Text(n, "id") == TriggerNodeId);
        var ordered = triggerIndex > 0 ? new List<JsonObject> { given[triggerIndex] }.Concat(given.Where((_, i) => i != triggerIndex)).ToList() : given;

        var hasErrorEdge = edges.Where(e => Text(e, "port") == "error").Select(e => Text(e, "from") ?? "").ToHashSet(StringComparer.Ordinal);

        var nodes = new List<JsonObject>();
        foreach (var node in ordered)
        {
            var o = new JsonObject { ["id"] = node["id"]?.DeepClone(), ["type"] = node["type"]?.DeepClone(), ["config"] = node["config"] is JsonObject c ? c.DeepClone() : new JsonObject() };
            if (node["name"] != null) o["name"] = node["name"]!.DeepClone();
            if (node["position"] != null) o["position"] = node["position"]!.DeepClone();
            if (node["lane"] != null) o["lane"] = node["lane"]!.DeepClone();
            if (CanonicalPolicy(node, hasErrorEdge.Contains(Text(node, "id") ?? "")) is { } policy) o["policy"] = policy;
            nodes.Add(o);
        }

        var nodeIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++) nodeIndex.TryAdd(Text(nodes[i], "id") ?? "", i);
        int Rank(JsonObject edge)
        {
            var from = Text(edge, "from") ?? "";
            if (!nodeIndex.TryGetValue(from, out var at)) return 0;
            var node = nodes[at];
            var ports = registry.NodePorts(Text(node, "type") ?? "", node["config"] as JsonObject ?? new JsonObject());
            var rank = ports.ToList().IndexOf(Text(edge, "port") ?? "");
            return rank >= 0 ? rank : ports.Count;
        }
        int NodeAt(JsonObject edge) => nodeIndex.TryGetValue(Text(edge, "from") ?? "", out var at) ? at : int.MaxValue;
        var sorted = edges
            .Select((edge, position) => (edge, position))
            .OrderBy(x => NodeAt(x.edge)).ThenBy(x => Rank(x.edge)).ThenBy(x => x.position)
            .Select((x, i) => new JsonObject
            {
                ["id"] = $"e{i + 1}",
                ["from"] = x.edge["from"]?.DeepClone(),
                ["to"] = x.edge["to"]?.DeepClone(),
                ["port"] = x.edge["port"]?.DeepClone(),
            }).ToList();

        var result = new JsonObject { ["schema"] = 1, ["nodes"] = new JsonArray([.. nodes]), ["edges"] = new JsonArray([.. sorted.Cast<JsonNode?>()]) };
        if (definition["variables"] is JsonObject variables && variables.Count > 0) result["variables"] = variables.DeepClone();
        if (definition["permissions"] is JsonArray permissions && permissions.Count > 0) result["permissions"] = permissions.DeepClone();
        if (CanonicalLimits(definition["limits"]) is { } limits) result["limits"] = limits;
        if (definition["scope"] is { } scope)
        {
            // A malformed value is kept as written, so validation can name it
            result["scope"] = ScopeProblem(scope) != null ? scope.DeepClone() : new JsonObject { ["plugin"] = ((JsonObject)scope)["plugin"]!.DeepClone(), ["id"] = ((JsonObject)scope)["id"]!.DeepClone() };
        }
        if (definition["runners"] is { } runners)
        {
            // A malformed value is kept as written, so validation can name it
            if (runners is not JsonObject written || FlowActorRules.Validate(written, "runners").Count > 0) result["runners"] = runners.DeepClone();
            else if (!(FlowActors.FromJson(written) ?? new FlowActors()).IsEmpty) result["runners"] = FlowActorRules.Canonical(written);
        }
        return result;
    }

    /// <summary>Why a value is not a scope (<c>{ plugin, id }</c>, nothing else), or null.</summary>
    public static string? ScopeProblem(JsonNode? scope)
    {
        if (scope is not JsonObject o) return "scope must be an object: plugin, id";
        var extra = o.Select(p => p.Key).FirstOrDefault(k => k != "plugin" && k != "id");
        if (extra != null) return $"scope has an unknown key: {extra}";
        if (!FlowExpression.IsString(o["plugin"], out var plugin) || !ScopePluginPattern.IsMatch(plugin)) return "scope.plugin must be a plugin id (a letter, then letters, digits and -, at most 40)";
        if (!FlowExpression.IsString(o["id"], out var id) || !ScopeIdPattern.IsMatch(id)) return "scope.id must be 1 to 100 characters without white space";
        return null;
    }

    private static JsonObject? CanonicalPolicy(JsonObject node, bool errorEdge)
    {
        if (node["policy"] is not JsonObject policy) return null;
        var o = new JsonObject();
        void Keep(string key, Func<JsonNode, bool> isDefault)
        {
            if (policy[key] is { } v && !isDefault(v)) o[key] = v.DeepClone();
        }
        Keep("retries", v => FlowExpression.IsNumber(v, out var d) && d == DefaultRetries);
        Keep("retryDelay", v => FlowExpression.IsString(v, out var s) && s == DefaultRetryDelay);
        Keep("retryStrategy", v => FlowExpression.IsString(v, out var s) && s == DefaultRetryStrategy);
        Keep("timeout", v => FlowExpression.IsString(v, out var s) && s == DefaultTimeout(Text(node, "type") ?? ""));
        Keep("onError", v => FlowExpression.IsString(v, out var s) && s == (errorEdge ? "branch" : "fail"));
        return o.Count > 0 ? o : null;
    }

    private static JsonObject? CanonicalLimits(JsonNode? node)
    {
        if (node is not JsonObject limits) return null;
        var o = new JsonObject();
        if (limits["maxConcurrentRuns"] is { } a && !(FlowExpression.IsNumber(a, out var da) && da == DefaultMaxConcurrentRuns)) o["maxConcurrentRuns"] = a.DeepClone();
        if (limits["overlap"] is { } b && !(FlowExpression.IsString(b, out var sb) && sb == DefaultOverlap)) o["overlap"] = b.DeepClone();
        if (limits["maxQueued"] is { } c && !(FlowExpression.IsNumber(c, out var dc) && dc == DefaultMaxQueued)) o["maxQueued"] = c.DeepClone();
        return o.Count > 0 ? o : null;
    }
}
