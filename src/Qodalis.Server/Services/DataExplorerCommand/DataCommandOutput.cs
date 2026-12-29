using System.Globalization;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Qodalis.Server.Abstractions;
using Qodalis.Server.Abstractions.DataExplorer;
using Qodalis.Server.Models;

namespace Qodalis.Server.Services;

/// <summary>Writes the answers of the facade as output v2 blocks (tables with the column types, key-value blocks, code, trees).</summary>
internal static partial class DataCommandOutput
{
    /// <summary>A cell as the table block takes it: numbers stay numbers, text is made safe for a terminal.</summary>
    public static object? CellOf(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return null;
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String:
                        return DataCommandText.Cell(v.GetValue<string>());
                    case JsonValueKind.True:
                        return true;
                    case JsonValueKind.False:
                        return false;
                    case JsonValueKind.Number:
                        if (Long(v) is { } whole) return whole;
                        return double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
                            ? number
                            : DataCommandText.Cell(v.ToJsonString());
                }
                return DataCommandText.Cell(v.ToJsonString());
            default:
                return DataCommandText.Cell(node.ToJsonString());
        }
    }

    /// <summary>A whole number of an answer (however the node holds it), or <c>null</c>.</summary>
    public static long? Long(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && long.TryParse(v.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;

    public static string[] TagsOf(JsonNode? node) =>
        node is JsonArray array ? [.. array.Select(item => DataCommandText.Cell(item?.ToString() ?? string.Empty))] : [];

    /// <summary>Writes rows as a table: a column whose cells are all numbers is a number column, the rest text.</summary>
    public static void WriteTable(ICliOutput output, IReadOnlyList<string> titles, IReadOnlyList<object?[]> rows, IReadOnlyList<string?>? types = null)
    {
        var columns = new List<CliColumn>();
        for (var i = 0; i < titles.Count; i++)
        {
            var type = types?[i];
            if (type == null)
            {
                var numeric = rows.Count > 0
                    && rows.All(r => r[i] == null || r[i] is long or double)
                    && rows.Any(r => r[i] is long or double);
                type = numeric ? CliColumnTypes.Number : CliColumnTypes.Text;
            }
            columns.Add(new CliColumn { Key = $"c{i}", Title = DataCommandText.Cell(titles[i]), Type = type });
        }
        output.Table(rows, columns);
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToString();

    public static string Plural(long n, string one, string many) => n == 1 ? one : many;

    /// <summary>One result set: the statement (of a script), the rows as a table with their column types, the notes.</summary>
    public static void WriteSet(ICliOutput output, JsonObject set, string? heading = null)
    {
        if (heading != null) output.Info(DataCommandText.Cell(heading));
        if (Str(set["error"]) is { Length: > 0 } error) output.Error(DataCommandText.Safe(DataExplorerSecrets.Scrub(error)));
        var rows = set["rows"] as JsonArray ?? [];
        var names = (set["columns"] as JsonArray)?.Select(c => Str(c) ?? string.Empty).ToList() ?? [];
        var types = set["columnTypes"] as JsonArray;
        List<object?[]> matrix;
        if (rows.Count > 0 && rows[0] is JsonObject)
        {
            // Document rows: the keys of the first rows are the columns
            var keys = new List<string>(names);
            foreach (var row in rows.Take(50))
                if (row is JsonObject document)
                    foreach (var (key, _) in document)
                        if (!keys.Contains(key)) keys.Add(key);
            names = keys;
            matrix = [.. rows.Select(row => names.Select(key => CellOf((row as JsonObject)?[key])).ToArray())];
        }
        else
        {
            matrix = [.. rows.Select(row => (row as JsonArray)?.Select(CellOf).ToArray() ?? [CellOf(row)])];
        }
        if (names.Count > 0)
        {
            var titles = names.Select((name, i) => types != null && i < types.Count && Str(types[i]) is { Length: > 0 } type ? $"{name} ({type})" : name).ToList();
            WriteTable(output, titles, matrix);
        }
        var affected = set["affectedRows"];
        var rowCount = Long(set["rowCount"]) ?? matrix.Count;
        if (affected != null) output.Success($"{affected} row{(Long(affected) == 1 ? "" : "s")} affected");
        else if (names.Count > 0)
        {
            var time = Long(set["executionTime"]) is { } ms ? $" in {ms} ms" : "";
            output.Info($"{rowCount} row{(rowCount == 1 ? "" : "s")}{time}");
        }
        if (set["truncated"] is JsonValue truncated && truncated.TryGetValue<bool>(out var cut) && cut)
            output.Warning("Truncated: more rows exist than are shown (the source caps the rows of a result; narrow the query or lower --max-rows).");
    }

    /// <summary>The result of a query: every result set one after another, the notices of the database, the query as it ran.</summary>
    public static void WriteResult(ICliOutput output, JsonObject data)
    {
        var sets = data["results"] is JsonArray { Count: > 0 } results ? results.OfType<JsonObject>().ToList() : [data];
        for (var i = 0; i < sets.Count; i++)
        {
            var statement = Str(sets[i]["statement"]);
            WriteSet(output, sets[i], sets.Count > 1 ? $"Result {i + 1} of {sets.Count}{(statement != null ? $": {statement.Trim()}" : "")}" : null);
        }
        foreach (var message in data["messages"] as JsonArray ?? [])
            output.Info(DataCommandText.Safe(DataExplorerSecrets.Scrub(Str(message) ?? string.Empty)));
        if (Str(data["executedQuery"]) is { Length: > 0 } ran) output.Info($"Ran as: {DataCommandText.Cell(ran)}");
    }

    /// <summary>The refusal or failure of an operation: its code and message, scrubbed of credentials.</summary>
    public static void WriteFailure(ICliOutput output, DataAnswer answer) =>
        output.Error(DataCommandText.Safe($"{(answer.ErrorCode != null ? $"{answer.ErrorCode}: " : "")}{answer.Error ?? "The operation failed"}"));

    [GeneratedRegex(@"\s+--confirm(\s+\S+)?\s*$")]
    private static partial Regex ConfirmSuffix();

    /// <summary>The statements a request that changes data would run, the token and the command line that confirms them.</summary>
    public static void WriteConfirmation(ICliOutput output, DataAnswer answer, CliProcessCommand command)
    {
        var confirmation = answer.Confirmation!;
        output.Warning("Not executed: this request changes data. Show it to the person; run it only if they agree, with the token below (single use, valid for 5 minutes, only for exactly this source, text and parameters).");
        WriteTable(output, ["Statement", "Kind", "Object", "Estimated rows"],
            [.. confirmation.Statements.Select(s => new object?[] { DataCommandText.Cell(s.Statement.Trim()), s.Kind, s.Object == null ? null : DataCommandText.Cell(s.Object), s.EstimatedRows })],
            [CliColumnTypes.Code, CliColumnTypes.Text, CliColumnTypes.Text, CliColumnTypes.Number]);
        output.KeyValue(new Dictionary<string, object?> { ["Token"] = confirmation.Token });
        var raw = ConfirmSuffix().Replace(command.RawCommand ?? string.Empty, string.Empty).Trim();
        if (raw.Length > 0) output.Code($"{raw} --confirm {confirmation.Token}", null, "Run it again with");
    }
}
