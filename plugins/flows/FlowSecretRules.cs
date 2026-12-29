using System.Text.Json.Nodes;
using Qodalis.Server.Expressions;

namespace Qodalis.Server.Plugin.Flows;

/// <summary>
/// The rules of contract section 22.2 on the settings of a step: an expression that reads <c>secrets</c> is a bare reference (<c>secret_expression</c> otherwise), and only a step type
/// that sends a value out of the process may read it at all (<c>secret_not_allowed</c>).
/// </summary>
public static class FlowSecretRules
{
    private static bool Flag(JsonObject? schema, string key) => schema?[key] is JsonValue v && v.TryGetValue(out bool b) && b;

    private static string? Format(JsonObject? schema) => schema?["format"] is JsonValue v && v.TryGetValue(out string? f) ? f : null;

    /// <summary>The expressions of a string setting: the whole text for a <c>format: expression</c> field, else one per <c>{{ }}</c>. Unparseable text has none (another check reports it).</summary>
    private static List<FlowExpressionNode> ExpressionsOf(string value, JsonObject? schema)
    {
        if (Flag(schema, "verbatim")) return [];
        try
        {
            if (Format(schema) == "expression") return value.Trim().Length == 0 ? [] : [FlowExpression.Parse(value)];
            return [.. FlowExpression.ParseTemplate(value).Parts.Where(p => p.Node != null).Select(p => p.Node!)];
        }
        catch (FlowExpressionException)
        {
            return [];
        }
    }

    /// <param name="allowed">The step type may read secrets.</param>
    /// <param name="skip">A top-level setting left out (a webhook's <c>secret</c>, which has its own rule).</param>
    public static List<FlowIssue> Issues(JsonObject? schema, JsonObject? config, bool allowed, string? skip = null)
    {
        var output = new List<FlowIssue>();
        void Walk(JsonNode? value, JsonObject? at, string path)
        {
            if (FlowExpression.IsString(value, out var text))
            {
                foreach (var node in ExpressionsOf(text, at))
                {
                    if (!FlowExpression.ReadsSecrets(node)) continue;
                    if (!FlowExpression.IsBareSecretReference(node)) output.Add(new FlowIssue("secret_expression", $"{path}: {FlowExpression.SecretExpressionMessage}", Field: path));
                    else if (!allowed) output.Add(new FlowIssue("secret_not_allowed", $"{path}: this step cannot read secrets; only steps that send a value out (HTTP, command, message, database query, custom action) can", Field: path));
                }
            }
            else if (value is JsonArray array)
            {
                var items = at?["items"] as JsonObject;
                for (var i = 0; i < array.Count; i++) Walk(array[i], items, path.Length > 0 ? $"{path}.{i}" : i.ToString());
            }
            else if (value is JsonObject obj)
            {
                var properties = at?["properties"] as JsonObject;
                foreach (var (key, item) in obj)
                    if (!(skip != null && path.Length == 0 && key == skip)) Walk(item, properties?[key] as JsonObject, path.Length > 0 ? $"{path}.{key}" : key);
            }
        }
        Walk(config, schema, "");
        return output;
    }

    /// <summary>The names of the secrets the settings of a step read (<c>secrets.NAME</c>, <c>secrets["NAME"]</c>, one field of it), without repeats.</summary>
    public static List<string> NamesOf(JsonObject? schema, JsonObject? config)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? value, JsonObject? at)
        {
            if (FlowExpression.IsString(value, out var text))
            {
                foreach (var node in ExpressionsOf(text, at))
                    if (FlowExpression.ReadsSecrets(node) && FlowExpression.SecretNameRead(node) is { } name) names.Add(name);
            }
            else if (value is JsonArray array)
            {
                foreach (var item in array) Walk(item, at?["items"] as JsonObject);
            }
            else if (value is JsonObject obj)
            {
                var properties = at?["properties"] as JsonObject;
                foreach (var (key, item) in obj) Walk(item, properties?[key] as JsonObject);
            }
        }
        Walk(config, schema);
        return [.. names];
    }

    /// <summary>A webhook's <c>secret</c>: empty, or exactly one <c>{{ secrets.NAME }}</c> (<c>secret_literal</c> otherwise).</summary>
    public static FlowIssue? WebhookSecretIssue(JsonNode? secret)
    {
        // Anything but text is already invalid_field (the settings schema)
        if (!FlowExpression.IsString(secret, out var text) || text.Length == 0) return null;
        try
        {
            var parts = FlowExpression.ParseTemplate(text).Parts;
            if (parts.Count == 1 && parts[0].Node is { } node && FlowExpression.IsBareSecretReference(node) && !FlowExpression.IsIndexedSecret(node)) return null;
        }
        catch (FlowExpressionException)
        {
            // falls through to the issue
        }
        return new FlowIssue("secret_literal", "secret must be a reference to a server secret, exactly {{ secrets.NAME }}, never the secret itself", Field: "secret");
    }
}
