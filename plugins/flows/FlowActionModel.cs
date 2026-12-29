using Qodalis.Server.Security;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Definitions;
using Qodalis.Server.Expressions;
using Qodalis.Server.Parameters;
using ParameterList = Qodalis.Server.Parameters.Parameters;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// A custom action (contract section 7a): a stored definition that becomes the step type <c>custom.&lt;name&gt;</c>. Definitions are <see cref="JsonObject"/>s
/// (<c>{ name, title?, description?, icon?, group?, inputs?, run, output? }</c>); <c>inputs</c> is the shared parameter list (section 7b).
/// </summary>
public static class FlowActionModel
{
    public const string Prefix = "custom.";
    public const string DefaultGroup = "Custom";

    public static readonly IReadOnlyList<string> Kinds = ["command", "http", "flow"];

    private static readonly Regex NamePattern = new(@"^[a-z][a-z0-9_]{0,39}\z", RegexOptions.CultureInvariant);
    private static readonly Regex ReservedGroup = new(@"^(trigger|control|action)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The names an expression of <c>run</c> reads.</summary>
    public static readonly IReadOnlyList<string> RunRoots = ["input", "secrets", "run", "flow"];

    /// <summary>The names the <c>output</c> reads.</summary>
    public static readonly IReadOnlyList<string> OutputRoots = ["input", "result"];

    private static readonly IReadOnlyDictionary<string, string> Snake = new Dictionary<string, string>(StringComparer.Ordinal) { ["continue_on_error"] = "continueOnError", ["expect_status"] = "expectStatus" };

    public static bool IsValidName(string name) => NamePattern.IsMatch(name);

    public static string TypeOf(string name) => Prefix + name;

    private static FlowIssue Issue(string code, string field, string message) => new(code, message, "error", Field: field);

    private static bool Text(JsonNode? node, int max) => FlowExpression.IsString(node, out var s) && s.Length <= max;

    private static bool Empty(JsonNode? value) => value switch
    {
        null => true,
        JsonArray a => a.Count == 0,
        _ => FlowExpression.IsString(value, out var s) && s.Length == 0,
    };

    /// <summary>The spec's YAML writes <c>continue_on_error</c> and <c>expect_status</c> in <c>run</c>, the JSON of the API the camelCase ones: both are accepted (the keys become camelCase).</summary>
    public static JsonObject Normalize(JsonObject definition)
    {
        var copy = (JsonObject)definition.DeepClone();
        if (copy["run"] is JsonObject run)
        {
            var renamed = new JsonObject();
            foreach (var (key, value) in run.ToList())
            {
                run.Remove(key);
                renamed[Snake.GetValueOrDefault(key, key)] = value;
            }
            copy["run"] = renamed;
        }
        return copy;
    }

    private const int MaxPermissions = 50;
    private static readonly System.Text.RegularExpressions.Regex PermissionName = new(@"^(\*|[a-z][a-z0-9_.-]*(:([a-z0-9_.-]+|\*))*)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.ECMAScript);

    /// <summary>The action's own permission list (default none).</summary>
    public static IReadOnlyList<string> PermissionsOf(JsonObject definition) =>
        definition["permissions"] is JsonArray list ? [.. list.Select(p => FlowExpression.ToText(p))] : [];

    /// <summary>What an action holds while it runs: an entry of either list that the other list grants (an action with no list holds nothing).</summary>
    public static List<string> EffectivePermissions(IEnumerable<string>? using_, IEnumerable<string>? own)
    {
        var a = using_?.ToList() ?? [];
        var b = own?.ToList() ?? [];
        return [.. a.Where(p => QdPermissionMatcher.HasPermission(b, p)).Concat(b.Where(p => QdPermissionMatcher.HasPermission(a, p))).Distinct()];
    }

    /// <summary>The canonical form: empty members dropped, <c>group</c> and <c>inputs</c> left as written (the defaults are applied when the type is built).</summary>
    public static JsonObject Canonicalize(JsonObject definition)
    {
        var output = new JsonObject { ["name"] = definition["name"]?.DeepClone() };
        foreach (var key in new[] { "title", "description", "icon", "group" })
            if (FlowExpression.IsString(definition[key], out var s) && s.Length > 0) output[key] = s;
        if (definition["inputs"] is JsonArray { Count: > 0 } inputs) output["inputs"] = ParameterList.Canonicalize(inputs);
        if (definition["permissions"] is JsonArray { Count: > 0 } permissions) output["permissions"] = permissions.DeepClone();
        var run = new JsonObject();
        if (definition["run"] is JsonObject given)
            foreach (var (key, value) in given)
                if (!Empty(value) && value is not null) run[key] = value.DeepClone();
        output["run"] = run;
        var o = definition["output"];
        if ((FlowExpression.IsString(o, out var text) && text.Trim().Length > 0) || o is JsonObject or JsonArray) output["output"] = o!.DeepClone();
        return output;
    }

    /// <summary>Checks every template of a value: it parses, and reads only the allowed roots.</summary>
    private static void CheckTemplates(JsonNode? value, string field, IReadOnlyList<string> allowed, List<FlowIssue> issues)
    {
        if (FlowExpression.IsString(value, out var text))
        {
            if (FlowExpression.CheckTemplate(text) is { } error)
            {
                issues.Add(Issue("invalid_expression", field, $"{field}: {error.Message} (position {error.Position})"));
                return;
            }
            if (!text.Contains("{{", StringComparison.Ordinal)) return;
            var roots = new HashSet<string>(StringComparer.Ordinal);
            foreach (var part in FlowExpression.ParseTemplate(text).Parts)
            {
                if (part.Node == null) continue;
                FlowExpression.ExpressionRoots(part.Node, roots);
                if (FlowExpression.ReadsSecrets(part.Node) && !FlowExpression.IsBareSecretReference(part.Node)) issues.Add(Issue("secret_expression", field, $"{field}: {FlowExpression.SecretExpressionMessage}"));
            }
            foreach (var root in roots)
                if (!allowed.Contains(root)) issues.Add(Issue("invalid_expression", field, $"{field}: {root} is not available here (use {string.Join(", ", allowed)})"));
        }
        else if (value is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++) CheckTemplates(array[i], $"{field}.{i}", allowed, issues);
        }
        else if (value is JsonObject obj)
        {
            foreach (var (key, item) in obj) CheckTemplates(item, $"{field}.{key}", allowed, issues);
        }
    }

    /// <summary>The problems of a definition (empty when it is fine). <c>Field</c> is a dotted path (<c>inputs.0.name</c>, <c>run.url</c>).</summary>
    public static List<FlowIssue> Validate(JsonNode? definition)
    {
        var issues = new List<FlowIssue>();
        if (definition is not JsonObject d) return [Issue("invalid_field", "", "the definition must be an object")];
        if (!(FlowExpression.IsString(d["name"], out var name) && NamePattern.IsMatch(name))) issues.Add(Issue("invalid_field", "name", "name must match ^[a-z][a-z0-9_]{0,39}$"));
        if (d["title"] != null && !Text(d["title"], 200)) issues.Add(Issue("invalid_field", "title", "title must be text of at most 200 characters"));
        if (d["description"] != null && !Text(d["description"], 2000)) issues.Add(Issue("invalid_field", "description", "description must be text of at most 2000 characters"));
        if (d["icon"] != null && !Text(d["icon"], 16)) issues.Add(Issue("invalid_field", "icon", "icon must be text of at most 16 characters"));
        if (d["group"] != null && (!Text(d["group"], 60) || FlowExpression.ToText(d["group"]) == "" || ReservedGroup.IsMatch(FlowExpression.ToText(d["group"]))))
            issues.Add(Issue("invalid_field", "group", "group must be text of at most 60 characters, not trigger, control or action"));

        if (d["permissions"] != null)
        {
            if (d["permissions"] is not JsonArray list || list.Count > MaxPermissions || list.Any(p => !(FlowExpression.IsString(p, out var n) && PermissionName.IsMatch(n))))
                issues.Add(Issue("invalid_field", "permissions", $"permissions must be a list of at most {MaxPermissions} permission names such as http:request or users:*"));
        }

        issues.AddRange(ParameterList.Validate(d["inputs"], "inputs", (value, at) =>
        {
            var found = new List<FlowIssue>();
            CheckTemplates(JsonValue.Create(value), at, RunRoots, found);
            return found.Select(f => new ParameterIssue(f.Code, f.Field ?? "", f.Message));
        }).Select(p => Issue(p.Code, p.Field, p.Message)));

        if (d["run"] is not JsonObject run) issues.Add(Issue("missing_field", "run", "run is required: what the action does"));
        else
        {
            var kind = FlowExpression.IsString(run["type"], out var t) ? t : FlowExpression.ToText(run["type"]);
            if (!Kinds.Contains(kind)) issues.Add(Issue("invalid_field", "run.type", $"run.type must be one of {string.Join(", ", Kinds)}"));
            else issues.AddRange(Qodalis.Server.Definitions.RunKinds.Validate(run, "run").Select(r => Issue(r.Code, r.Field, r.Message)));
            var rest = new JsonObject();
            foreach (var (key, value) in run)
                if (key != "type") rest[key] = value?.DeepClone();
            CheckTemplates(rest, "run", RunRoots, issues);
        }

        var output = d["output"];
        if (output != null)
        {
            if (FlowExpression.IsString(output, out var expression))
            {
                if (expression.Length > 2000) issues.Add(Issue("invalid_field", "output", "output must be an expression of at most 2000 characters"));
                else if (expression.Trim().Length > 0)
                {
                    if (FlowExpression.Check(expression) is { } error) issues.Add(Issue("invalid_expression", "output", $"output: {error.Message} (position {error.Position})"));
                    else
                    {
                        foreach (var root in FlowExpression.ExpressionRoots(FlowExpression.Parse(expression)))
                            if (!OutputRoots.Contains(root)) issues.Add(Issue("invalid_expression", "output", $"output: {root} is not available here (use {string.Join(", ", OutputRoots)})"));
                    }
                }
            }
            else if (output is JsonObject or JsonArray) CheckTemplates(output, "output", OutputRoots, issues);
            else issues.Add(Issue("invalid_field", "output", "output must be an expression, or an object or list of templates"));
        }
        return issues;
    }

    /// <summary>The kind of the action's <c>run</c>.</summary>
    public static string KindOf(JsonObject definition) => FlowExpression.IsString((definition["run"] as JsonObject)?["type"], out var t) ? t : "";

    /// <summary>The permissions a flow using the action's step must grant.</summary>
    public static IReadOnlyList<string> RequiredPermissions(JsonObject definition) => KindOf(definition) switch
    {
        "http" => ["http:request"],
        "flow" => ["flows:run"],
        _ => [],
    };

    /// <summary>The settings form of the step: one property per input.</summary>
    public static JsonObject ConfigSchema(JsonObject definition) => ParameterList.ToSchema(definition["inputs"]);

    public static string Title(JsonObject definition, string name) => FlowExpression.IsString(definition["title"], out var s) && s.Length > 0 ? s : name;

    public static string Group(JsonObject definition) => FlowExpression.IsString(definition["group"], out var s) && s.Length > 0 ? s : DefaultGroup;
}
