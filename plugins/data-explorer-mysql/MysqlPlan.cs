using System.Globalization;
using System.Text.Json;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mysql;

/// <summary>
/// Turns the answer of MySQL's <c>EXPLAIN FORMAT=JSON</c> into a plan tree. MariaDB answers another shape; a shape this reader
/// does not know gives <c>null</c>, and the provider then shows the JSON as text.
/// </summary>
internal static class MysqlPlan
{
    /// <summary>Operations that wrap the rest of the block, with the label they get.</summary>
    private static readonly (string Key, string Label)[] Wrappers =
    [
        ("ordering_operation", "Order"),
        ("grouping_operation", "Group"),
        ("duplicates_removal", "Remove duplicates"),
        ("buffer_result", "Buffer result"),
        ("windowing", "Window"),
    ];

    private static bool IsObject(JsonElement e, string key, out JsonElement value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static string? Str(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? NumberOf(JsonElement e, string key)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.Number => v.GetDouble(),
            JsonValueKind.String when double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) => n,
            _ => null,
        };
    }

    private static string Scalar(JsonElement v) => v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();

    /// <summary>The scalar entries of an object (and the arrays of scalars, joined) as properties, minus the keys already shown.</summary>
    private static List<DataExplorerProperty> PropertiesOf(JsonElement source, ISet<string> skip)
    {
        var properties = new List<DataExplorerProperty>();
        foreach (var property in source.EnumerateObject())
        {
            if (skip.Contains(property.Name) || property.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (property.Value.ValueKind == JsonValueKind.Array && property.Value.EnumerateArray().All(v => v.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)))
                properties.Add(new DataExplorerProperty { Name = property.Name, Value = string.Join(", ", property.Value.EnumerateArray().Select(Scalar)) });
            else if (property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                properties.Add(new DataExplorerProperty { Name = property.Name, Value = Scalar(property.Value) });
        }
        return properties;
    }

    private static DataExplorerPlanNode WithProperties(DataExplorerPlanNode node, List<DataExplorerProperty> properties)
    {
        if (properties.Count > 0) node.Properties = properties;
        return node;
    }

    /// <summary>The node of a <c>table</c> entry: the table, how it is read, its cost and rows.</summary>
    private static DataExplorerPlanNode TableNode(JsonElement table)
    {
        var access = Str(table, "access_type");
        var name = Str(table, "table_name") ?? "table";
        var label = access != null ? $"{access} on {name}" : name;
        if (Str(table, "key") is { } key) label += $" using {key}";
        double? cost = IsObject(table, "cost_info", out var info) ? NumberOf(info, "prefix_cost") : null;
        var rows = NumberOf(table, "rows_examined_per_scan");
        var node = new DataExplorerPlanNode { Label = label };
        if (Str(table, "attached_condition") is { } condition) node.Detail = condition;
        if (cost != null) node.Cost = cost;
        if (rows != null) node.Rows = rows;
        WithProperties(node, PropertiesOf(table, new HashSet<string> { "table_name", "access_type", "key", "attached_condition", "rows_examined_per_scan" }));
        if (IsObject(table, "materialized_from_subquery", out var materialized) && IsObject(materialized, "query_block", out var block))
            node.Children.Add(BlockNode(block, "Materialized subquery"));
        node.Children.AddRange(SubqueryNodes(table));
        return node;
    }

    /// <summary>Subqueries a block or table lists under <c>*_subqueries</c> keys.</summary>
    private static List<DataExplorerPlanNode> SubqueryNodes(JsonElement source)
    {
        var nodes = new List<DataExplorerPlanNode>();
        foreach (var property in source.EnumerateObject())
        {
            if (!property.Name.EndsWith("_subqueries", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var sub in property.Value.EnumerateArray())
            {
                if (IsObject(sub, "query_block", out var block)) nodes.Add(BlockNode(block, "Subquery"));
            }
        }
        return nodes;
    }

    /// <summary>The nodes a block, or an operation inside one, holds.</summary>
    private static List<DataExplorerPlanNode> ChildrenOf(JsonElement container)
    {
        var nodes = new List<DataExplorerPlanNode>();
        if (container.TryGetProperty("nested_loop", out var nested) && nested.ValueKind == JsonValueKind.Array)
        {
            var loop = new DataExplorerPlanNode { Label = "Nested loop" };
            foreach (var item in nested.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object) loop.Children.AddRange(ChildrenOf(item));
            }
            nodes.Add(loop);
        }
        if (IsObject(container, "table", out var table)) nodes.Add(TableNode(table));
        foreach (var (key, label) in Wrappers)
        {
            if (!IsObject(container, key, out var inner)) continue;
            var node = new DataExplorerPlanNode { Label = label, Children = ChildrenOf(inner) };
            WithProperties(node, PropertiesOf(inner, new HashSet<string>()));
            nodes.Add(node);
        }
        if (IsObject(container, "union_result", out var union))
        {
            var node = new DataExplorerPlanNode { Label = "Union" };
            if (union.TryGetProperty("query_specifications", out var specs) && specs.ValueKind == JsonValueKind.Array)
            {
                foreach (var spec in specs.EnumerateArray())
                {
                    if (IsObject(spec, "query_block", out var block)) node.Children.Add(BlockNode(block, "Query block"));
                }
            }
            WithProperties(node, PropertiesOf(union, new HashSet<string>()));
            nodes.Add(node);
        }
        nodes.AddRange(SubqueryNodes(container));
        return nodes;
    }

    private static DataExplorerPlanNode BlockNode(JsonElement block, string fallbackLabel)
    {
        var id = NumberOf(block, "select_id");
        var node = new DataExplorerPlanNode { Label = id == null ? fallbackLabel : $"{fallbackLabel} #{id.Value.ToString("0.###############", CultureInfo.InvariantCulture)}", Children = ChildrenOf(block) };
        if (Str(block, "message") is { } message) node.Detail = message;
        if (IsObject(block, "cost_info", out var info) && NumberOf(info, "query_cost") is { } cost) node.Cost = cost;
        return node;
    }

    /// <summary>The tree of an <c>EXPLAIN FORMAT=JSON</c> answer (an object with <c>query_block</c>), or <c>null</c>.</summary>
    public static DataExplorerPlanNode? TreeOf(JsonElement answer)
    {
        if (!IsObject(answer, "query_block", out var block)) return null;
        var node = BlockNode(block, "Query block");
        return node.Children.Count > 0 || node.Detail != null ? node : null;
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
