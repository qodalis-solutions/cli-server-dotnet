using System.Globalization;
using System.Text.Json.Nodes;
using MongoDB.Bson;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Plugin.DataExplorer.Mongo;

/// <summary>
/// The pieces of the MongoDB provider that need no connection: turning parsed query data into driver values, the driver's values
/// into ones JSON can carry, inferring fields from sampled documents, index and plan shaping.
/// </summary>
internal static class MongoSupport
{
    /// <summary>
    /// The projection of a browse over the given field names. MongoDB refuses a projection in which one path is a prefix of another
    /// ("Path collision at address.city" for <c>address</c> and <c>address.city</c>), and the described fields list both a
    /// sub-document and its members. Only the paths without a listed ancestor are projected: the sub-document stands for its members,
    /// and the engine applies the dropped and masked columns to the documents it gets back. The <c>_id</c> is left out unless asked for.
    /// </summary>
    public static MongoDB.Bson.BsonDocument ProjectionOf(IEnumerable<string> fields)
    {
        var unique = fields.Distinct(StringComparer.Ordinal).ToList();
        var kept = unique.Where(f => !unique.Any(other => other != f && f.StartsWith(other + ".", StringComparison.Ordinal))).ToList();
        var projection = new MongoDB.Bson.BsonDocument();
        foreach (var field in kept) projection[field] = 1;
        if (!kept.Contains("_id")) projection["_id"] = 0;
        return projection;
    }

    private const int MaxPlainDepth = 64;

    /// <summary>
    /// Turns parsed query data (plain JSON plus the extended JSON wrappers <c>{$oid}</c>, <c>{$date}</c>, <c>{$numberLong}</c> and
    /// <c>{$numberDecimal}</c>) into a driver value. Nothing here reads text as code.
    /// </summary>
    /// <exception cref="InvalidOperationException">A wrapper holds an invalid value (an ObjectId that is not 24 hex digits, a date that is not a date).</exception>
    public static BsonValue ToDriverValue(JsonNode? node)
    {
        if (node is null) return BsonNull.Value;
        try
        {
            var document = BsonDocument.Parse("{\"v\":" + node.ToJsonString() + "}");
            return document["v"];
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or IOException)
        {
            throw new InvalidOperationException($"Invalid value in the query: {ex.Message}");
        }
    }

    /// <summary>A value as compact JSON (extended JSON for driver types), cut to <paramref name="max"/> characters.</summary>
    public static string CompactJson(BsonValue value, int max = 300)
    {
        string text;
        try
        {
            text = value.ToJson(new MongoDB.Bson.IO.JsonWriterSettings { OutputMode = MongoDB.Bson.IO.JsonOutputMode.RelaxedExtendedJson });
        }
        catch (Exception)
        {
            text = value.ToString() ?? string.Empty;
        }
        return text.Length > max ? text[..max] + "..." : text;
    }

    /// <summary>The BSON type name of a value (<c>int</c>, <c>long</c>, <c>double</c>, <c>decimal</c>, <c>string</c>, <c>bool</c>, <c>date</c>, <c>objectId</c>, <c>object</c>, <c>array</c>, <c>binData</c>, <c>null</c>, ...).</summary>
    public static string BsonTypeOf(BsonValue? value) => value?.BsonType switch
    {
        null or BsonType.Null or BsonType.Undefined => "null",
        BsonType.String => "string",
        BsonType.Boolean => "bool",
        BsonType.Int32 => "int",
        BsonType.Int64 => "long",
        BsonType.Double => "double",
        BsonType.Decimal128 => "decimal",
        BsonType.DateTime => "date",
        BsonType.Array => "array",
        BsonType.Document => "object",
        BsonType.ObjectId => "objectId",
        BsonType.Binary => "binData",
        BsonType.RegularExpression => "regex",
        BsonType.Symbol => "symbol",
        BsonType.Timestamp => "timestamp",
        BsonType.JavaScript or BsonType.JavaScriptWithScope => "javascript",
        BsonType.MinKey => "minKey",
        BsonType.MaxKey => "maxKey",
        var other => other.ToString()!.ToLowerInvariant(),
    };

    private sealed class FieldStats
    {
        public SortedSet<string> Types { get; } = new(StringComparer.Ordinal);
        public int Present;
    }

    /// <summary>
    /// Infers fields from sampled documents: the union of top-level keys in first-seen order, nested object keys flattened one level
    /// with dots (<c>address.city</c>). A field's <c>type</c> is the sorted, <c>|</c>-joined set of BSON type names seen; it is
    /// nullable when it was missing or null in any sampled document; <c>_id</c> is the primary key.
    /// </summary>
    public static List<DataExplorerField> InferFields(IReadOnlyList<BsonDocument> docs)
    {
        var stats = new Dictionary<string, FieldStats>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var doc in docs)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string Note(string name, BsonValue value)
            {
                if (!stats.TryGetValue(name, out var entry))
                {
                    entry = new FieldStats();
                    stats[name] = entry;
                    order.Add(name);
                }
                var type = BsonTypeOf(value);
                entry.Types.Add(type);
                if (type != "null") entry.Present++;
                // a field counts once per document even when a key repeats through flattening
                if (!seen.Add(name)) entry.Present--;
                return type;
            }
            foreach (var element in doc)
            {
                var type = Note(element.Name, element.Value);
                if (type == "object")
                {
                    foreach (var inner in element.Value.AsBsonDocument) Note($"{element.Name}.{inner.Name}", inner.Value);
                }
            }
        }
        return order.Select(name => new DataExplorerField
        {
            Name = name,
            Type = string.Join("|", stats[name].Types),
            Nullable = stats[name].Present < docs.Count,
            Key = name == "_id" ? DataExplorerFieldKey.Primary : null,
        }).ToList();
    }

    /// <summary>Maps a <c>listIndexes</c> entry: fields in key order; <c>type</c> is text, 2dsphere, hashed, ttl or partial when it applies.</summary>
    public static DataExplorerIndex DescribeIndex(BsonDocument index)
    {
        var key = index.TryGetValue("key", out var k) && k.IsBsonDocument ? k.AsBsonDocument : new BsonDocument();
        var fields = key.Names.ToList();
        string? type = null;
        var values = key.Values.ToList();
        if (values.Any(v => v.IsString && v.AsString == "text"))
        {
            type = "text";
            if (index.TryGetValue("weights", out var weights) && weights.IsBsonDocument) fields = weights.AsBsonDocument.Names.ToList();
        }
        else if (values.Any(v => v.IsString && v.AsString == "2dsphere")) type = "2dsphere";
        else if (values.Any(v => v.IsString && v.AsString == "hashed")) type = "hashed";
        else if (index.Contains("expireAfterSeconds")) type = "ttl";
        else if (index.Contains("partialFilterExpression")) type = "partial";
        var name = index.TryGetValue("name", out var n) ? n.ToString() : string.Empty;
        return new DataExplorerIndex
        {
            Name = name!,
            Fields = fields,
            Unique = index.TryGetValue("unique", out var unique) && unique.IsBoolean && unique.AsBoolean || name == "_id_",
            Primary = name == "_id_",
            Type = type,
        };
    }

    private static DataExplorerPlanNode StageNode(BsonDocument stage, int depth)
    {
        var node = stage.TryGetValue("queryPlan", out var plan) && plan.IsBsonDocument ? plan.AsBsonDocument : stage;
        var children = new List<DataExplorerPlanNode>();
        if (depth < 64)
        {
            if (node.TryGetValue("inputStage", out var input) && input.IsBsonDocument) children.Add(StageNode(input.AsBsonDocument, depth + 1));
            if (node.TryGetValue("inputStages", out var inputs) && inputs.IsBsonArray)
                foreach (var item in inputs.AsBsonArray.Where(i => i.IsBsonDocument)) children.Add(StageNode(item.AsBsonDocument, depth + 1));
            if (node.TryGetValue("shards", out var shards) && shards.IsBsonArray)
            {
                foreach (var shard in shards.AsBsonArray.Where(s => s.IsBsonDocument).Select(s => s.AsBsonDocument))
                {
                    var winning = shard.TryGetValue("winningPlan", out var w) && w.IsBsonDocument ? w.AsBsonDocument : null;
                    children.Add(new DataExplorerPlanNode
                    {
                        Label = shard.TryGetValue("shardName", out var shardName) ? shardName.ToString()! : "shard",
                        Children = winning != null ? [StageNode(winning, depth + 1)] : [],
                    });
                }
            }
        }
        string? detail = node.TryGetValue("indexName", out var indexName) && !indexName.IsBsonNull ? indexName.ToString()
            : node.TryGetValue("filter", out var filter) && !(filter.IsBsonNull) ? CompactJson(filter) : null;
        return new DataExplorerPlanNode
        {
            Label = node.TryGetValue("stage", out var stageName) && !stageName.IsBsonNull ? stageName.ToString()! : "STAGE",
            Detail = detail,
            Children = children,
        };
    }

    /// <summary>A node per pipeline stage: the last stage is the root and every earlier stage is its child, so rows flow up.</summary>
    private static DataExplorerPlanNode PipelineNode(IEnumerable<BsonDocument> stages)
    {
        DataExplorerPlanNode? node = null;
        foreach (var stage in stages)
        {
            var name = stage.Names.FirstOrDefault();
            var value = name != null ? stage[name] : null;
            DataExplorerPlanNode next;
            if (name == "$cursor" && value is { IsBsonDocument: true } cursor
                && cursor.AsBsonDocument.TryGetValue("queryPlanner", out var planner) && planner.IsBsonDocument
                && planner.AsBsonDocument.TryGetValue("winningPlan", out var winning) && winning.IsBsonDocument)
            {
                next = new DataExplorerPlanNode { Label = "$cursor", Children = [StageNode(winning.AsBsonDocument, 0)] };
            }
            else
            {
                next = new DataExplorerPlanNode { Label = name ?? "stage", Detail = value != null ? CompactJson(value) : null, Children = [] };
            }
            if (node != null) next.Children.Add(node);
            node = next;
        }
        return node ?? new DataExplorerPlanNode { Label = "AGGREGATE" };
    }

    /// <summary>
    /// Maps the driver's <c>queryPlanner</c> explain to a plan tree. Stage nodes use the stage name as label, the index name or the
    /// filter as detail and <c>inputStage</c>, <c>inputStages</c> and <c>shards</c> as children. An aggregate whose explain has
    /// <c>stages</c> gets a node per stage.
    /// </summary>
    public static DataExplorerPlanNode PlanOf(BsonDocument raw)
    {
        if (raw.TryGetValue("stages", out var stages) && stages.IsBsonArray) return PipelineNode(stages.AsBsonArray.Where(s => s.IsBsonDocument).Select(s => s.AsBsonDocument));
        if (raw.TryGetValue("queryPlanner", out var planner) && planner.IsBsonDocument
            && planner.AsBsonDocument.TryGetValue("winningPlan", out var winning) && winning.IsBsonDocument)
            return StageNode(winning.AsBsonDocument, 0);
        if (raw.TryGetValue("shards", out var shards) && shards.IsBsonDocument)
        {
            return new DataExplorerPlanNode
            {
                Label = "SHARDS",
                Children = shards.AsBsonDocument.Where(e => e.Value.IsBsonDocument).Select(e => new DataExplorerPlanNode { Label = e.Name, Children = [PlanOf(e.Value.AsBsonDocument)] }).ToList(),
            };
        }
        return new DataExplorerPlanNode { Label = "PLAN" };
    }

    /// <summary>
    /// Turns a value the driver read into one the data explorer's value rules can carry: a 64-bit integer stays a <c>long</c> (the
    /// engine sends it as a number inside the safe range and as an exact decimal string outside it), a <c>Decimal128</c> its exact text,
    /// an <c>ObjectId</c> its 24 hex digits, a UUID its text, other binary data bytes, a <c>Timestamp</c> <c>{ $timestamp: { t, i } }</c>,
    /// <c>MinKey</c> and <c>MaxKey</c> <c>{ $minKey: 1 }</c> and <c>{ $maxKey: 1 }</c>, a regular expression <c>{ $regex, $options }</c>,
    /// a symbol its text, and code <c>{ $code, $scope? }</c>. Documents and arrays are converted inside.
    /// </summary>
    public static object? ToPlainValue(BsonValue? value, int depth = 0)
    {
        if (value is null) return null;
        switch (value.BsonType)
        {
            case BsonType.Null:
            case BsonType.Undefined:
                return null;
            case BsonType.String:
                return value.AsString;
            case BsonType.Boolean:
                return value.AsBoolean;
            case BsonType.Int32:
                return value.AsInt32;
            case BsonType.Int64:
                return value.AsInt64;
            case BsonType.Double:
                return value.AsDouble;
            case BsonType.Decimal128:
                return value.AsDecimal128.ToString();
            case BsonType.DateTime:
                return value.ToUniversalTime();
            case BsonType.ObjectId:
                return value.AsObjectId.ToString();
            case BsonType.Binary:
            {
                var binary = value.AsBsonBinaryData;
                if (binary.SubType == BsonBinarySubType.UuidStandard && binary.Bytes.Length >= 16) return UuidText(binary.Bytes);
                return binary.Bytes;
            }
            case BsonType.Timestamp:
            {
                var stamp = value.AsBsonTimestamp;
                return new OrderedDictionary<string, object?> { ["$timestamp"] = new OrderedDictionary<string, object?> { ["t"] = (long)(uint)stamp.Timestamp, ["i"] = (long)(uint)stamp.Increment } };
            }
            case BsonType.MinKey:
                return new OrderedDictionary<string, object?> { ["$minKey"] = 1L };
            case BsonType.MaxKey:
                return new OrderedDictionary<string, object?> { ["$maxKey"] = 1L };
            case BsonType.RegularExpression:
            {
                var regex = value.AsBsonRegularExpression;
                return new OrderedDictionary<string, object?> { ["$regex"] = regex.Pattern, ["$options"] = regex.Options };
            }
            case BsonType.Symbol:
                return value.AsBsonSymbol.Name;
            case BsonType.JavaScript:
                return new OrderedDictionary<string, object?> { ["$code"] = value.AsBsonJavaScript.Code };
            case BsonType.JavaScriptWithScope:
            {
                var code = value.AsBsonJavaScriptWithScope;
                return new OrderedDictionary<string, object?> { ["$code"] = code.Code, ["$scope"] = ToPlainValue(code.Scope, depth + 1) };
            }
            case BsonType.Array:
                if (depth > MaxPlainDepth) return value.ToString();
                return value.AsBsonArray.Select(item => ToPlainValue(item, depth + 1)).ToList();
            case BsonType.Document:
            {
                if (depth > MaxPlainDepth) return value.ToString();
                var copy = new OrderedDictionary<string, object?>(StringComparer.Ordinal);
                foreach (var element in value.AsBsonDocument) copy[element.Name] = ToPlainValue(element.Value, depth + 1);
                return copy;
            }
            default:
                return value.ToString();
        }
    }

    /// <summary>The text of a UUID's 16 bytes (<c>11111111-2222-4333-8444-555555555555</c>).</summary>
    private static string UuidText(byte[] bytes)
    {
        var hex = Convert.ToHexString(bytes, 0, 16).ToLowerInvariant();
        return string.Create(CultureInfo.InvariantCulture, $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}");
    }

    /// <summary>The rows of a result of documents: one dictionary each.</summary>
    public static OrderedDictionary<string, object?> DocumentRow(BsonDocument document) => (OrderedDictionary<string, object?>)ToPlainValue(document)!;
}
