using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Parameters;

/// <summary>The types a parameter can have.</summary>
public static class ParameterTypes
{
    public const string String = "string";
    public const string Text = "text";
    public const string Number = "number";
    public const string Boolean = "boolean";
    public const string Select = "select";
    public const string Json = "json";

    public static readonly IReadOnlyList<string> All = [String, Text, Number, Boolean, Select, Json];
}

/// <summary>A parameter declaration (contract 2026-12-24-flows-and-events-design.md section 7b).</summary>
public sealed record ParameterDefinition(string Name, string Type, string? Title = null, string? Description = null, bool Required = false, JsonNode? Default = null, IReadOnlyList<string>? Options = null, JsonObject? Choices = null)
{
    /// <summary>Reads a declaration from its JSON object, leniently: what is missing or of another type is left out (validate the list first).</summary>
    public static ParameterDefinition FromJson(JsonObject json)
    {
        List<string>? options = null;
        if (json["options"] is JsonArray array) options = [.. array.Select(o => FlowExpression.IsString(o, out var s) ? s : "")];
        return new ParameterDefinition(
            Name: Str(json["name"]) ?? "",
            Type: Str(json["type"]) ?? "",
            Title: Str(json["title"]),
            Description: Str(json["description"]),
            Required: FlowExpression.IsBool(json["required"], out var required) && required,
            Default: json["default"]?.DeepClone(),
            Options: options,
            Choices: json["choices"] as JsonObject);
    }

    /// <summary>The declarations of a list (what is not an object is skipped).</summary>
    public static List<ParameterDefinition> ListFrom(JsonNode? list) =>
        list is JsonArray array ? [.. array.OfType<JsonObject>().Select(FromJson)] : [];

    private static string? Str(JsonNode? node) => FlowExpression.IsString(node, out var s) ? s : null;
}

/// <summary>A problem of a parameter list, in the shape flows and jobs report issues (always an error).</summary>
public sealed record ParameterIssue(string Code, string Field, string Message)
{
    public string Severity => "error";
}

/// <summary>Values that do not fit the list: <c>Code</c> is <c>invalid_input</c>, <c>Field</c> the parameter (empty when the values are not an object).</summary>
public sealed class ParameterValuesException(string field, string message) : Exception(message)
{
    public string Code => "invalid_input";
    public string Field { get; } = field;
}

/// <summary>
/// Parameters: the one model for what a person can fill in to start something (a custom action's inputs, a flow's manual trigger, a runtime job).
/// The list, its validation, the JSON Schema a form is built from, and the check of values against it with defaults applied.
/// </summary>
public static class Parameters
{
    public const int MaxParameters = 30;
    public const string NameHelp = "name must match ^[a-z][a-zA-Z0-9_]{0,39}$";

    private static readonly Regex ProviderPattern = new(@"^[a-z0-9][a-z0-9_.-]{0,63}\z", RegexOptions.CultureInvariant);
    private static readonly Regex NamePattern = new(@"^[a-z][a-zA-Z0-9_]{0,39}\z", RegexOptions.CultureInvariant);

    public static bool IsValidName(string name) => NamePattern.IsMatch(name);

    private static ParameterIssue Issue(string code, string field, string message) => new(code, field, message);

    private static bool IsText(JsonNode? value, int max) => FlowExpression.IsString(value, out var s) && s.Length <= max;

    // JavaScript's `includes` on whatever `options` holds: a list holds its members, a text holds its substrings, anything else nothing
    private static bool OptionsInclude(JsonNode? options, string value) => options switch
    {
        JsonArray array => array.Any(o => FlowExpression.IsString(o, out var s) && s == value),
        _ when FlowExpression.IsString(options, out var s) => s.Contains(value, StringComparison.Ordinal),
        _ => false,
    };

    /// <summary>Does <paramref name="value"/> fit the type of the declaration? (<c>null</c> always does: that is "no value".)</summary>
    private static bool Fits(string? type, JsonNode? options, JsonNode? value, bool hasChoices = false)
    {
        if (value == null) return true;
        switch (type)
        {
            case ParameterTypes.String:
            case ParameterTypes.Text:
                return FlowExpression.IsString(value, out _);
            case ParameterTypes.Number:
                return FlowExpression.IsNumber(value, out var d) && double.IsFinite(d);
            case ParameterTypes.Boolean:
                return FlowExpression.IsBool(value, out _);
            case ParameterTypes.Select:
                return FlowExpression.IsString(value, out var s) && (hasChoices ? s.Length > 0 : OptionsInclude(options, s));
            case ParameterTypes.Json:
                return value is JsonObject or JsonArray;
            default:
                return false;
        }
    }

    /// <summary>
    /// The problems of a parameter list (empty when it is fine). <c>Field</c> is <c>&lt;field&gt;.&lt;index&gt;.&lt;key&gt;</c>; <paramref name="field"/> itself defaults
    /// to <c>params</c> (a custom action says <c>inputs</c>). <paramref name="onDefault"/> lets the caller check more of a text default (a template, for instance).
    /// </summary>
    public static List<ParameterIssue> Validate(JsonNode? list, string field = "params", Func<string, string, IEnumerable<ParameterIssue>>? onDefault = null)
    {
        var issues = new List<ParameterIssue>();
        if (list == null) return issues;
        if (list is not JsonArray array) return [Issue("invalid_field", field, $"{field} must be a list")];
        if (array.Count > MaxParameters) issues.Add(Issue("invalid_field", field, $"at most {MaxParameters} parameters"));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < array.Count; i++)
        {
            var at = (string key) => $"{field}.{i}.{key}";
            if (array[i] is not JsonObject raw)
            {
                issues.Add(Issue("invalid_field", $"{field}.{i}", "a parameter must be an object"));
                continue;
            }
            if (!FlowExpression.IsString(raw["name"], out var name) || !NamePattern.IsMatch(name)) issues.Add(Issue("invalid_field", at("name"), NameHelp));
            else if (!seen.Add(name)) issues.Add(Issue("invalid_field", at("name"), $"the name {name} is used twice"));
            if (raw.ContainsKey("title") && !IsText(raw["title"], 200)) issues.Add(Issue("invalid_field", at("title"), "title must be text of at most 200 characters"));
            if (raw.ContainsKey("description") && !IsText(raw["description"], 2000)) issues.Add(Issue("invalid_field", at("description"), "description must be text of at most 2000 characters"));
            var type = FlowExpression.IsString(raw["type"], out var t) ? t : null;
            if (type == null || !ParameterTypes.All.Contains(type))
            {
                issues.Add(Issue("invalid_field", at("type"), $"type must be one of {string.Join(", ", ParameterTypes.All)}"));
                continue;
            }
            if (raw.ContainsKey("required") && !FlowExpression.IsBool(raw["required"], out _)) issues.Add(Issue("invalid_field", at("required"), "required must be true or false"));
            if (type == ParameterTypes.Select && raw.ContainsKey("choices"))
            {
                // The options come from a choice provider of the server instead of a fixed list; any text is a value
                if (raw["choices"] is not JsonObject choices || !FlowExpression.IsString(choices["provider"], out var provider) || !ProviderPattern.IsMatch(provider))
                    issues.Add(Issue("invalid_field", at("choices"), "choices needs a provider id"));
                else if (raw.ContainsKey("options")) issues.Add(Issue("invalid_field", at("options"), "a select has options or choices, not both"));
            }
            else if (type == ParameterTypes.Select)
            {
                var options = raw["options"] as JsonArray;
                var texts = options?.Select(o => FlowExpression.IsString(o, out var s) ? s : null).ToList();
                if (options == null || options.Count == 0 || texts!.Any(s => string.IsNullOrEmpty(s)) || texts!.Distinct(StringComparer.Ordinal).Count() != texts!.Count)
                    issues.Add(Issue("missing_field", at("options"), "a select needs options: a list of distinct, non-empty texts"));
            }
            else if (raw.ContainsKey("options")) issues.Add(Issue("invalid_field", at("options"), "only a select has options"));
            if (type != ParameterTypes.Select && raw.ContainsKey("choices")) issues.Add(Issue("invalid_field", at("choices"), "only a select has choices"));
            var def = raw["default"];
            if (!Fits(type, raw["options"], def, type == ParameterTypes.Select && raw["choices"] is JsonObject)) issues.Add(Issue("invalid_field", at("default"), $"the default does not match the type {type}"));
            else if ((type is ParameterTypes.String or ParameterTypes.Text) && FlowExpression.IsString(def, out var defaultText) && onDefault != null) issues.AddRange(onDefault(defaultText, at("default")));
        }
        return issues;
    }

    /// <summary>A parameter list in the canonical form: empty members dropped, <c>required</c> only when true. Members are written in the order name, title, description, type, required, default, options, choices.</summary>
    public static JsonArray Canonicalize(JsonArray list)
    {
        var output = new JsonArray();
        foreach (var item in list)
        {
            if (item is not JsonObject p)
            {
                output.Add(item?.DeepClone());
                continue;
            }
            var o = new JsonObject { ["name"] = p["name"]?.DeepClone() };
            if (FlowExpression.IsTruthy(p["title"])) o["title"] = p["title"]!.DeepClone();
            if (FlowExpression.IsTruthy(p["description"])) o["description"] = p["description"]!.DeepClone();
            o["type"] = p["type"]?.DeepClone();
            if (FlowExpression.IsTruthy(p["required"])) o["required"] = true;
            if (p["default"] != null) o["default"] = p["default"]!.DeepClone();
            if (FlowExpression.IsString(p["type"], out var type) && type == ParameterTypes.Select && p["options"] is JsonArray options) o["options"] = options.DeepClone();
            if (FlowExpression.IsString(p["type"], out var kind) && kind == ParameterTypes.Select && p["choices"] is JsonObject choices) o["choices"] = choices.DeepClone();
            output.Add(o);
        }
        return output;
    }

    /// <summary>The JSON Schema of a list: titles, descriptions, defaults, <c>enum</c> for a select, <c>format: multiline</c> for text, <c>required</c> for what has no default.</summary>
    public static JsonObject ToSchema(JsonNode? list)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var p in ParameterDefinition.ListFrom(list))
        {
            JsonObject Base(JsonObject head)
            {
                head["title"] = p.Title ?? p.Name;
                if (!string.IsNullOrEmpty(p.Description)) head["description"] = p.Description;
                if (p.Default != null) head["default"] = p.Default.DeepClone();
                return head;
            }
            switch (p.Type)
            {
                case ParameterTypes.String: properties[p.Name] = Base(new JsonObject { ["type"] = "string" }); break;
                case ParameterTypes.Text: properties[p.Name] = Base(new JsonObject { ["type"] = "string", ["format"] = "multiline" }); break;
                case ParameterTypes.Number: properties[p.Name] = Base(new JsonObject { ["type"] = "number" }); break;
                case ParameterTypes.Boolean: properties[p.Name] = Base(new JsonObject { ["type"] = "boolean" }); break;
                case ParameterTypes.Select when p.Choices != null: properties[p.Name] = Base(new JsonObject { ["type"] = "string", ["choices"] = p.Choices.DeepClone() }); break;
                case ParameterTypes.Select: properties[p.Name] = Base(new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. (p.Options ?? []).Select(o => (JsonNode?)JsonValue.Create(o))]) }); break;
                case ParameterTypes.Json: properties[p.Name] = Base(new JsonObject()); break;
            }
            if (p.Required && p.Default == null) required.Add(p.Name);
        }
        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (required.Count > 0) schema["required"] = required;
        return schema;
    }

    /// <summary>
    /// Checks <paramref name="values"/> against the list and returns them with the defaults applied (parameters without a value or default stay absent).
    /// Throws <see cref="ParameterValuesException"/> (<c>invalid_input</c>) for an unknown name, a wrong type, a select outside its options, or a required parameter without a value.
    /// </summary>
    public static JsonObject Check(JsonNode? list, JsonNode? values)
    {
        if (values != null && values is not JsonObject) throw new ParameterValuesException("", "the values must be an object");
        var given = values as JsonObject ?? new JsonObject();
        var parameters = ParameterDefinition.ListFrom(list);
        var known = parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var (key, _) in given)
            if (!known.Contains(key)) throw new ParameterValuesException(key, $"{key} is not a parameter");
        var output = new JsonObject();
        foreach (var p in parameters)
        {
            var value = given[p.Name];
            if (value == null || (FlowExpression.IsString(value, out var text) && text.Length == 0)) value = p.Default;
            if (value == null)
            {
                if (p.Required) throw new ParameterValuesException(p.Name, $"{p.Name} is required");
                continue;
            }
            var options = p.Options == null ? null : new JsonArray([.. p.Options.Select(o => (JsonNode?)JsonValue.Create(o))]);
            if (!Fits(p.Type, options, value, p.Choices != null))
                throw new ParameterValuesException(p.Name, p.Type == ParameterTypes.Select && p.Choices == null ? $"{p.Name} must be one of {string.Join(", ", p.Options ?? [])}" : $"{p.Name} must be of type {p.Type}");
            output[p.Name] = value.DeepClone();
        }
        return output;
    }
}
