using Qodalis.Server.Expressions;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>The JSON Schema subset of contract section 7, as the validator and the engine check a node's config.</summary>
public static class FlowConfigCheck
{
    private static readonly Regex CronField = new(@"^[0-9*/,\-]+\z", RegexOptions.CultureInvariant);
    private static readonly Regex CronItem = new(@"^(\*|([0-9]+)(?:-([0-9]+))?)(?:/([0-9]+))?\z", RegexOptions.CultureInvariant);
    private static readonly (int Min, int Max)[] CronRanges = [(0, 59), (0, 23), (1, 31), (1, 12), (0, 7)];
    private static readonly Regex ZoneName = new(@"^[A-Za-z0-9_+\-/]+\z", RegexOptions.CultureInvariant);

    private static FlowIssue Issue(string code, string field, string message) => new(code, message, "error", Field: field);

    /// <summary>The problem of a 5-field cron expression (<c>*</c>, lists, ranges, steps; digits only), or null.</summary>
    public static string? CronProblem(string text)
    {
        var fields = Regex.Split(text.Trim(), @"\s+");
        if (fields.Length != 5) return "a cron expression has 5 fields: minute hour day-of-month month day-of-week";
        for (var i = 0; i < 5; i++)
        {
            var (min, max) = CronRanges[i];
            if (!CronField.IsMatch(fields[i])) return $"field {i + 1} may only hold digits, *, /, , and -";
            foreach (var item in fields[i].Split(','))
            {
                var m = CronItem.Match(item);
                if (!m.Success) return $"field {i + 1} has an invalid part \"{item}\"";
                var step = m.Groups[4];
                if (step.Success && Number(step.Value) < 1) return $"field {i + 1} has a step of 0";
                if (m.Groups[1].Value == "*") continue;
                var a = Number(m.Groups[2].Value);
                var hi = m.Groups[3];
                var b = hi.Success ? Number(hi.Value) : a;
                if (a < min || a > max || b < min || b > max) return $"field {i + 1} must be from {min} to {max}";
                if (hi.Success && a > b) return $"field {i + 1} has the range {a}-{b} backwards";
            }
        }
        return null;
    }

    private static double Number(string digits) => double.Parse(digits, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>True when <paramref name="zone"/> is an IANA time zone this runtime knows.</summary>
    public static bool IsTimeZone(string zone)
    {
        if (!ZoneName.IsMatch(zone)) return false;
        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(zone);
            return true;
        }
        catch (Exception e) when (e is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static FlowIssue ExpressionIssue(string path, FlowExpressionException error) =>
        Issue("invalid_expression", path, $"{path}: {error.Message} (position {error.Position})");

    /// <summary>Every string below <paramref name="value"/> is a template: an unparseable <c>{{ }}</c> is <c>invalid_expression</c> at its dotted path.</summary>
    private static void CheckTemplates(JsonNode? value, string path, bool rendered, List<FlowIssue> output)
    {
        if (rendered) return;
        if (FlowExpression.IsString(value, out var text))
        {
            if (FlowExpression.CheckTemplate(text) is { } error) output.Add(ExpressionIssue(path, error));
        }
        else if (value is JsonArray array)
        {
            for (var i = 0; i < array.Count; i++) CheckTemplates(array[i], $"{path}.{i}", rendered, output);
        }
        else if (value is JsonObject obj)
        {
            foreach (var (key, v) in obj) CheckTemplates(v, $"{path}.{key}", rendered, output);
        }
    }

    private static string EnumText(JsonArray values) => string.Join(", ", values.Select(FlowExpression.ToText));

    private static bool InEnum(JsonArray values, JsonNode? value) => values.Any(e => FlowExpression.DeepEqual(e, value));

    private static void CheckValue(JsonObject schema, JsonNode? value, string path, bool rendered, List<FlowIssue> output, bool inList = false)
    {
        var type = FlowModel.Text(schema, "type");
        var format = FlowModel.Text(schema, "format");
        void Bad(string what) => output.Add(Issue("invalid_field", path, $"{path} must be {what}"));
        // An expression field of a rendered config holds the expression's value, of any type
        if (rendered && format == "expression") return;
        var enumValues = schema["enum"] as JsonArray;

        if (type == "string")
        {
            // In a list of strings a number is accepted and stays as written (contract section 7: `expectStatus: [200]`)
            if (inList && FlowExpression.IsNumber(value, out var n) && double.IsFinite(n)) return;
            if (!FlowExpression.IsString(value, out var text)) { Bad("a string"); return; }
            if (enumValues != null && !InEnum(enumValues, value)) { Bad($"one of {EnumText(enumValues)}"); return; }
            // A verbatim field is text, never a template (the step's own rule says what it may hold)
            if (schema["verbatim"] is JsonValue vb && vb.TryGetValue(out bool isVerbatim) && isVerbatim) return;
            if (format == "expression")
            {
                if (FlowExpression.Check(text) is { } error) output.Add(ExpressionIssue(path, error));
                return;
            }
            if (!rendered)
            {
                if (FlowExpression.CheckTemplate(text) is { } templateError) { output.Add(ExpressionIssue(path, templateError)); return; }
                if (text.Contains("{{", StringComparison.Ordinal)) return; // a placeholder: the rendered value is checked when the step runs
            }
            if (format == "cron")
            {
                if (CronProblem(text) is { } problem) Bad($"a valid cron expression ({problem})");
            }
            else if (format == "time-zone")
            {
                if (!IsTimeZone(text)) Bad("an IANA time zone");
            }
            else if (format == "duration")
            {
                if (FlowModel.ParseDuration(text) == null) Bad("a duration such as 30s, 5m or 1.5h");
            }
            return;
        }
        if (type is "number" or "integer")
        {
            if (!FlowExpression.IsNumber(value, out var d) || !double.IsFinite(d)) { Bad(type == "integer" ? "an integer" : "a number"); return; }
            if (type == "integer" && d != Math.Floor(d)) { Bad("an integer"); return; }
            if (schema["minimum"] is { } min && FlowExpression.IsNumber(min, out var lo) && d < lo) { Bad($"at least {FlowExpression.ToText(min)}"); return; }
            if (schema["maximum"] is { } max && FlowExpression.IsNumber(max, out var hi) && d > hi) { Bad($"at most {FlowExpression.ToText(max)}"); return; }
            if (enumValues != null && !InEnum(enumValues, value)) Bad($"one of {EnumText(enumValues)}");
            return;
        }
        if (type == "boolean")
        {
            if (!FlowExpression.IsBool(value, out _)) Bad("true or false");
            return;
        }
        if (type == "array")
        {
            if (value is not JsonArray array) { Bad("a list"); return; }
            var items = schema["items"] as JsonObject;
            for (var i = 0; i < array.Count; i++)
            {
                if (items != null) CheckValue(items, array[i], $"{path}.{i}", rendered, output, true);
                else CheckTemplates(array[i], $"{path}.{i}", rendered, output);
            }
            return;
        }
        if (type == "object")
        {
            if (value is not JsonObject obj) { Bad("an object"); return; }
            if (schema["properties"] is JsonObject) CheckObject(schema, obj, path, rendered, output);
            else CheckTemplates(obj, path, rendered, output);
            return;
        }
        // No type: any JSON value (`action.http` body, `control.end` output)
        if (enumValues != null && !InEnum(enumValues, value)) { Bad($"one of {EnumText(enumValues)}"); return; }
        CheckTemplates(value, path, rendered, output);
    }

    private static bool IsEmpty(JsonNode? value) => value == null || (FlowExpression.IsString(value, out var s) && s.Length == 0);

    private static void CheckObject(JsonObject schema, JsonObject config, string prefix, bool rendered, List<FlowIssue> output)
    {
        var properties = schema["properties"] as JsonObject ?? new JsonObject();
        var required = (schema["required"] as JsonArray)?.Select(r => FlowExpression.IsString(r, out var s) ? s : null).OfType<string>().ToList() ?? [];
        string At(string key) => prefix.Length > 0 ? $"{prefix}.{key}" : key;
        foreach (var key in required)
        {
            if (rendered && config.ContainsKey(key) && properties[key] is JsonObject p && FlowModel.Text(p, "format") == "expression") continue;
            config.TryGetPropertyValue(key, out var value);
            if (IsEmpty(value)) output.Add(Issue("missing_field", At(key), $"{At(key)} is required"));
        }
        foreach (var (key, value) in config)
        {
            if (properties[key] is not JsonObject property)
            {
                if (!(schema["additionalProperties"] is { } ap && FlowExpression.IsBool(ap, out var allowed) && allowed)) output.Add(Issue("invalid_field", At(key), $"{At(key)} is not a setting of this step"));
                else CheckTemplates(value, At(key), rendered, output);
                continue;
            }
            if (value == null || (FlowExpression.IsString(value, out var s) && s.Length == 0 && required.Contains(key))) continue;
            CheckValue(property, value, At(key), rendered, output);
        }
    }

    /// <summary>
    /// Checks a node's config against its type's schema: <c>missing_field</c> (a required field absent, null or empty), <c>invalid_field</c> (wrong type,
    /// outside an enum or range, a bad duration, cron or time zone, an unknown key unless the schema says <c>additionalProperties: true</c>) and
    /// <c>invalid_expression</c> (a <c>format: expression</c> field, or a <c>{{ }}</c> in any string, that does not parse). <c>field</c> is the dotted path.
    /// </summary>
    public static List<FlowIssue> Check(JsonObject schema, JsonObject? config)
    {
        var output = new List<FlowIssue>();
        CheckObject(schema, config ?? new JsonObject(), "", false, output);
        return output;
    }

    /// <summary>
    /// Checks a config after its templates were rendered, with the rules of <see cref="Check"/> for values: what a template produced is data (<c>{{</c> in it
    /// is text), an <c>expression</c> field holds any value, and formats are checked on the rendered text. A required field that rendered to null or an
    /// empty string is <c>missing_field</c>.
    /// </summary>
    public static List<FlowIssue> CheckRendered(JsonObject schema, JsonObject? config)
    {
        var output = new List<FlowIssue>();
        CheckObject(schema, config ?? new JsonObject(), "", true, output);
        return output;
    }

    /// <summary>
    /// Checks a run's input against a manual trigger's <c>inputSchema</c> (the same subset). An input is data: a <c>{{</c> in it is plain text, and keys the
    /// schema does not list are allowed unless it says <c>additionalProperties: false</c>. The first problem, with its dotted field.
    /// </summary>
    public static (string? Field, string Message)? CheckInput(JsonObject schema, JsonNode? input)
    {
        var problems = new List<(string? Field, string Message)>();
        void Visit(JsonObject s, JsonNode? value, string path)
        {
            void Bad(string what) => problems.Add((path.Length > 0 ? path : null, $"{(path.Length > 0 ? path : "the input")} must be {what}"));
            var type = FlowModel.Text(s, "type");
            if (s["enum"] is JsonArray values && !InEnum(values, value)) { Bad($"one of {EnumText(values)}"); return; }
            if (type == "string" && !FlowExpression.IsString(value, out _)) { Bad("a string"); return; }
            if (type is "number" or "integer")
            {
                var isNumber = FlowExpression.IsNumber(value, out var d) && double.IsFinite(d);
                if (!isNumber || (type == "integer" && d != Math.Floor(d))) { Bad(type == "integer" ? "an integer" : "a number"); return; }
                if (s["minimum"] is { } min && FlowExpression.IsNumber(min, out var lo) && d < lo) { Bad($"at least {FlowExpression.ToText(min)}"); return; }
                if (s["maximum"] is { } max && FlowExpression.IsNumber(max, out var hi) && d > hi) { Bad($"at most {FlowExpression.ToText(max)}"); return; }
            }
            if (type == "boolean" && !FlowExpression.IsBool(value, out _)) { Bad("true or false"); return; }
            if (type == "array")
            {
                if (value is not JsonArray array) { Bad("a list"); return; }
                if (s["items"] is JsonObject items) for (var i = 0; i < array.Count; i++) Visit(items, array[i], path.Length > 0 ? $"{path}.{i}" : i.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (type == "object")
            {
                if (value is not JsonObject obj) { Bad("an object"); return; }
                var properties = s["properties"] as JsonObject ?? new JsonObject();
                var prefix = path.Length > 0 ? $"{path}." : "";
                foreach (var r in s["required"] as JsonArray ?? [])
                {
                    if (!FlowExpression.IsString(r, out var key)) continue;
                    obj.TryGetPropertyValue(key, out var v);
                    if (IsEmpty(v)) problems.Add(($"{prefix}{key}", $"{prefix}{key} is required"));
                }
                foreach (var (key, v) in obj)
                {
                    if (properties[key] is JsonObject property)
                    {
                        if (v != null) Visit(property, v, $"{prefix}{key}");
                    }
                    else if (s["additionalProperties"] is { } ap && FlowExpression.IsBool(ap, out var allowed) && !allowed)
                        problems.Add(($"{prefix}{key}", $"{prefix}{key} is not an input of this flow"));
                }
            }
        }
        Visit(schema, input, "");
        return problems.Count > 0 ? problems[0] : null;
    }
}
