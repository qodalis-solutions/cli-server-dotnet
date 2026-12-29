using System.Globalization;
using System.Text.RegularExpressions;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mssql;

/// <summary>
/// Turns the XML plan SQL Server answers under <c>SET SHOWPLAN_XML ON</c> into a plan tree. Only the <c>RelOp</c> elements (the operators)
/// matter, so a small tolerant scanner reads the tags instead of a full XML parser: the operators nest in the XML as they nest in the plan,
/// and the operator's own <c>Object</c> element names the table or index it reads.
/// </summary>
internal static partial class MssqlPlan
{
    [GeneratedRegex(@"<(/?)([A-Za-z_][\w:.-]*)((?:[^>""']|""[^""]*""|'[^']*')*?)(/?)>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"([\w:.-]+)\s*=\s*(?:""([^""]*)""|'([^']*)')")]
    private static partial Regex Attribute();

    private static string Decode(string value) => value.Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"").Replace("&apos;", "'").Replace("&amp;", "&");

    private static Dictionary<string, string> AttributesOf(string text)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match match in Attribute().Matches(text))
            attributes[match.Groups[1].Value] = Decode(match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value);
        return attributes;
    }

    private static double? NumberOf(Dictionary<string, string> attributes, string key) =>
        attributes.TryGetValue(key, out var value) && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && double.IsFinite(n) ? n : null;

    /// <summary>An object name from the plan (<c>[dbo]</c>, <c>[Orders]</c>) without its brackets.</summary>
    private static string? Unbracket(string? name)
    {
        if (name == null) return null;
        if (name.StartsWith('[')) name = name[1..];
        if (name.EndsWith(']')) name = name[..^1];
        return name;
    }

    /// <summary>The attributes of a <c>RelOp</c> that become properties.</summary>
    private static readonly string[] PropertyAttributes = ["EstimateIO", "EstimateCPU", "AvgRowSize", "TableCardinality", "Parallel", "EstimatedExecutionMode"];

    private static DataExplorerPlanNode NodeOf(Dictionary<string, string> attributes)
    {
        var physical = attributes.GetValueOrDefault("PhysicalOp") ?? "Operator";
        var logical = attributes.GetValueOrDefault("LogicalOp");
        var node = new DataExplorerPlanNode { Label = !string.IsNullOrEmpty(logical) && logical != physical ? $"{physical} ({logical})" : physical };
        if (NumberOf(attributes, "EstimatedTotalSubtreeCost") is { } cost) node.Cost = cost;
        if (NumberOf(attributes, "EstimateRows") is { } rows) node.Rows = rows;
        var properties = PropertyAttributes.Where(attributes.ContainsKey).Select(key => new DataExplorerProperty { Name = key, Value = attributes[key] }).ToList();
        if (properties.Count > 0) node.Properties = properties;
        return node;
    }

    /// <summary>The detail an <c>Object</c> element gives its operator: <c>schema.table (index)</c>.</summary>
    private static string? ObjectDetail(Dictionary<string, string> attributes)
    {
        var table = Unbracket(attributes.GetValueOrDefault("Table"));
        if (string.IsNullOrEmpty(table)) return null;
        var schema = Unbracket(attributes.GetValueOrDefault("Schema"));
        var index = Unbracket(attributes.GetValueOrDefault("Index"));
        return $"{(!string.IsNullOrEmpty(schema) ? schema + "." : string.Empty)}{table}{(!string.IsNullOrEmpty(index) ? $" ({index})" : string.Empty)}";
    }

    /// <summary>
    /// The operators of a showplan XML as a tree: one root when the plan has one top operator, else a <c>Query plan</c> node holding each top
    /// operator. <c>null</c> when the text holds no <c>RelOp</c> (the provider then answers the XML as text).
    /// </summary>
    public static DataExplorerPlanNode? TreeOf(string xml)
    {
        var roots = new List<DataExplorerPlanNode>();
        var stack = new List<DataExplorerPlanNode>();
        // The element names open at each point, so a closing RelOp pops the stack and nothing else does
        var open = new List<DataExplorerPlanNode?>();
        foreach (Match match in Tag().Matches(xml))
        {
            var closing = match.Groups[1].Value.Length > 0;
            var name = match.Groups[2].Value;
            var rest = match.Groups[3].Value;
            var selfClosing = match.Groups[4].Value.Length > 0;
            if (closing)
            {
                if (open.Count > 0)
                {
                    var node = open[^1];
                    open.RemoveAt(open.Count - 1);
                    if (node != null && stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                }
                continue;
            }
            if (name == "RelOp")
            {
                var node = NodeOf(AttributesOf(rest));
                if (stack.Count > 0) stack[^1].Children.Add(node);
                else roots.Add(node);
                if (!selfClosing)
                {
                    stack.Add(node);
                    open.Add(node);
                }
                continue;
            }
            if (name == "Object" && stack.Count > 0)
            {
                var current = stack[^1];
                if (current.Detail == null) current.Detail = ObjectDetail(AttributesOf(rest));
            }
            if (!selfClosing) open.Add(null);
        }
        if (roots.Count == 0) return null;
        return roots.Count == 1 ? roots[0] : new DataExplorerPlanNode { Label = "Query plan", Children = roots };
    }
}
