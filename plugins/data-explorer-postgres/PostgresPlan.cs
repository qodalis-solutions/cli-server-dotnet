using System.Text.Json;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Postgres;

/// <summary>Turns the answer of PostgreSQL's <c>EXPLAIN (FORMAT JSON)</c> into a plan tree.</summary>
internal static class PostgresPlan
{
    /// <summary>Keys the label, cost, rows or children already say; every other scalar key becomes a property.</summary>
    private static readonly HashSet<string> ShownKeys = ["Node Type", "Relation Name", "Index Name", "Alias", "Total Cost", "Plan Rows", "Plans"];

    /// <summary>The conditions a node can carry, shown as its detail in this order.</summary>
    private static readonly string[] ConditionKeys = ["Index Cond", "Recheck Cond", "Hash Cond", "Merge Cond", "Join Filter", "Filter", "Sort Key", "Group Key"];

    private static string Text(JsonElement value) => value.ValueKind == JsonValueKind.Array
        ? string.Join(", ", value.EnumerateArray().Select(Text))
        : value.ValueKind == JsonValueKind.String ? value.GetString()! : value.GetRawText();

    private static DataExplorerPlanNode NodeOf(JsonElement plan)
    {
        string? Str(string key) => plan.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var label = Str("Node Type") ?? "Plan";
        if (Str("Index Name") is { } index) label += $" using {index}";
        if (Str("Relation Name") is { } relation) label += $" on {relation}";
        var detail = string.Join("; ", ConditionKeys.Where(k => plan.TryGetProperty(k, out _)).Select(k => $"{k}: {Text(plan.GetProperty(k))}"));
        var properties = new List<DataExplorerProperty>();
        foreach (var property in plan.EnumerateObject())
        {
            if (ShownKeys.Contains(property.Name) || ConditionKeys.Contains(property.Name)) continue;
            if (property.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Object or JsonValueKind.Array) continue;
            properties.Add(new DataExplorerProperty { Name = property.Name, Value = Text(property.Value) });
        }
        var node = new DataExplorerPlanNode { Label = label };
        if (detail.Length > 0) node.Detail = detail;
        if (plan.TryGetProperty("Total Cost", out var cost) && cost.ValueKind == JsonValueKind.Number) node.Cost = cost.GetDouble();
        if (plan.TryGetProperty("Plan Rows", out var rows) && rows.ValueKind == JsonValueKind.Number) node.Rows = rows.GetDouble();
        if (properties.Count > 0) node.Properties = properties;
        if (plan.TryGetProperty("Plans", out var children) && children.ValueKind == JsonValueKind.Array)
        {
            node.Children = children.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object).Select(NodeOf).ToList();
        }
        return node;
    }

    /// <summary>
    /// The tree of an <c>EXPLAIN (FORMAT JSON)</c> answer (an array with one object holding <c>Plan</c>), or <c>null</c> when the
    /// answer has another shape.
    /// </summary>
    public static DataExplorerPlanNode? TreeOf(JsonElement answer)
    {
        var first = answer.ValueKind == JsonValueKind.Array ? (answer.GetArrayLength() > 0 ? answer[0] : default) : answer;
        if (first.ValueKind != JsonValueKind.Object) return null;
        return first.TryGetProperty("Plan", out var plan) && plan.ValueKind == JsonValueKind.Object ? NodeOf(plan) : null;
    }

    /// <summary>Reads the text of the answer and builds its tree, <c>null</c> when it is not the JSON plan.</summary>
    public static DataExplorerPlanNode? TreeOf(string answer)
    {
        try
        {
            return TreeOf(JsonSerializer.Deserialize<JsonElement>(answer));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
