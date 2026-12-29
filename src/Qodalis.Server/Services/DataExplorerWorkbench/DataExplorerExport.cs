using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Services;

/// <summary>The formats an export can have.</summary>
public enum DataExplorerExportFormat { Csv, Json, Ndjson }

/// <summary>The formats of an export: their names, file extensions and content types.</summary>
public static class DataExplorerExportFormats
{
    /// <summary>The wire names, in the order the error message lists them.</summary>
    public static readonly IReadOnlyList<string> Names = ["csv", "json", "ndjson"];

    /// <summary>Reads a wire name; <c>false</c> for anything else.</summary>
    public static bool TryParse(string? name, out DataExplorerExportFormat format)
    {
        (var ok, format) = name switch
        {
            "csv" => (true, DataExplorerExportFormat.Csv),
            "json" => (true, DataExplorerExportFormat.Json),
            "ndjson" => (true, DataExplorerExportFormat.Ndjson),
            _ => (false, DataExplorerExportFormat.Csv),
        };
        return ok;
    }

    /// <summary>The file extension of a format.</summary>
    public static string ExtensionOf(DataExplorerExportFormat format) => format switch
    {
        DataExplorerExportFormat.Csv => "csv",
        DataExplorerExportFormat.Json => "json",
        _ => "ndjson",
    };

    /// <summary>The content type of a format.</summary>
    public static string ContentTypeOf(DataExplorerExportFormat format) => format switch
    {
        DataExplorerExportFormat.Csv => "text/csv; charset=utf-8",
        DataExplorerExportFormat.Json => "application/json",
        _ => "application/x-ndjson",
    };
}

/// <summary>
/// The body of <c>POST /export</c>: rows written to a stream as CSV, JSON or NDJSON, one chunk at a time. Each format has
/// countable records (a CSV line, an element of the JSON array, an NDJSON line), so a client that received exactly the
/// limit can tell the export may have been cut.
/// </summary>
/// <remarks>
/// CSV: a UTF-8 byte order mark, a header row, <c>\r\n</c> line ends, RFC 4180 quoting; null is an empty field, objects and
/// arrays are JSON text, <c>{ $binary }</c> values their base64 text, and text that could run as a formula gets a leading
/// quote (<see cref="GuardCsvText"/>). Rows that are objects use the keys of the first row as the header when no columns
/// are given. A result with no rows writes only the byte order mark, because its columns are not known. CSV cannot
/// change its columns midway: the header comes from the first chunk, and a later chunk is lined up under it by column
/// name (a value for a column the header lacks is dropped, a missing one is empty). JSON: one array with one object per
/// line; rows that are arrays become objects keyed by their chunk's column names (a repeated name gets <c>_2</c>,
/// <c>_3</c>); there is no fixed column list, so a field that first appears in a later chunk is exported. NDJSON: one such
/// object per line.
/// </remarks>
public sealed partial class DataExplorerExportWriter
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string Bom = "﻿";

    [GeneratedRegex(@"^[+-]?[0-9]+(\.[0-9]+)?([eE][+-]?[0-9]+)?\z")]
    private static partial Regex NumberText();

    private readonly DataExplorerExportFormat _format;
    private readonly Stream _output;
    private bool _started;
    private int _records;
    private List<string>? _csvColumns;

    /// <summary>Creates a writer.</summary>
    /// <param name="format">The format.</param>
    /// <param name="output">Where the bytes go; the caller has set the status line and headers.</param>
    public DataExplorerExportWriter(DataExplorerExportFormat format, Stream output)
    {
        _format = format;
        _output = output;
    }

    /// <summary>
    /// Spreadsheet-injection guard for CSV: a text cell that starts (after blanks) with <c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, their full-width forms, a tab or a
    /// carriage return is written with a single quote in front (<c>'=1+1</c>), which makes a spreadsheet show it as text
    /// instead of running it. A string that is a plain number (a 64-bit integer or a decimal, which travel as strings) is
    /// left as it is.
    /// </summary>
    public static string GuardCsvText(string text)
    {
        if (text.Length == 0 || NumberText().IsMatch(text)) return text;
        // A spreadsheet may trim blanks before the formula and reads the full-width signs as the ASCII ones
        var start = 0;
        while (start < text.Length && Qodalis.Server.Services.DataExplorerPolicyParts.JsText.IsSpace(text[start])) start++;
        return start < text.Length && text[start] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\uFF1D' or '\uFF0B' or '\uFF0D' or '\uFF20' ? "'" + text : text;
    }

    private static string CsvText(object? value)
    {
        switch (value)
        {
            case null: return string.Empty;
            case string s: return GuardCsvText(s);
            case bool b: return b ? "true" : "false";
            case long or int or short or byte or sbyte or ushort or uint or ulong: return Convert.ToString(value, CultureInfo.InvariantCulture)!;
            case double d: return DataExplorerJsNumber.ToString(d);
            case float f: return DataExplorerJsNumber.ToString(f);
            case decimal m: return m.ToString(CultureInfo.InvariantCulture);
        }
        if (TryGet(value, "$binary", out var binary) && binary is string base64) return GuardCsvText(base64);
        return JsonSerializer.Serialize(value, JsonOptions);
    }

    private static string CsvField(string text) => text.AsSpan().IndexOfAny("\",\r\n") >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;

    /// <summary>Column names made unique for an object per row: a repeated name gets the suffix <c>_2</c>, <c>_3</c>.</summary>
    public static List<string> UniqueNames(IReadOnlyList<string> columns)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new List<string>(columns.Count);
        foreach (var name in columns)
        {
            var candidate = name;
            var n = seen.TryGetValue(name, out var s) ? s : 1;
            while (used.Contains(candidate)) candidate = $"{name}_{++n}";
            seen[name] = n;
            used.Add(candidate);
            result.Add(candidate);
        }
        return result;
    }

    private static bool SameColumns(IReadOnlyList<string> a, IReadOnlyList<string> b) => a.Count == b.Count && a.Zip(b).All(p => p.First == p.Second);

    /// <summary>
    /// Where each column of <paramref name="header"/> is in <paramref name="columns"/> (-1: not there). A repeated name
    /// takes its occurrences in order, so two columns that share a name keep their own cells.
    /// </summary>
    private static int[] PositionsUnder(IReadOnlyList<string> header, IReadOnlyList<string> columns)
    {
        var next = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new int[header.Count];
        for (var i = 0; i < header.Count; i++)
        {
            var from = next.TryGetValue(header[i], out var n) ? n : 0;
            var at = -1;
            for (var j = from; j < columns.Count; j++)
            {
                if (columns[j] == header[i]) { at = j; break; }
            }
            if (at >= 0) next[header[i]] = at + 1;
            result[i] = at;
        }
        return result;
    }

    private static bool TryGet(object? row, string key, out object? value)
    {
        value = null;
        switch (row)
        {
            case IDictionary<string, object?> d: return d.TryGetValue(key, out value);
            case IReadOnlyDictionary<string, object?> r: return r.TryGetValue(key, out value);
            case JsonObject o: { var found = o.TryGetPropertyValue(key, out var node); value = node; return found; }
            case IDictionary legacy when legacy.Contains(key): value = legacy[key]; return true;
            default: return false;
        }
    }

    private static IEnumerable<string> KeysOf(object? row) => row switch
    {
        IDictionary<string, object?> d => d.Keys,
        IReadOnlyDictionary<string, object?> r => r.Keys,
        JsonObject o => o.Select(p => p.Key),
        IDictionary legacy => legacy.Keys.Cast<object>().Select(k => k.ToString() ?? string.Empty),
        _ => [],
    };

    /// <summary>An array row (cells), not a document: an <c>OrderedDictionary</c> is also an <see cref="IList"/>, so dictionaries are excluded first.</summary>
    private static bool IsCells(object? row) => row is IList and not byte[] and not IDictionary and not IDictionary<string, object?> and not IReadOnlyDictionary<string, object?>;

    /// <summary>The object of a row: its own keys when it is an object, else its chunk's column names (made unique).</summary>
    private static object ObjectOf(List<string>? names, object row)
    {
        if (!IsCells(row)) return row;
        var cells = (IList)row;
        var keys = names ?? UniqueNames(Enumerable.Range(1, cells.Count).Select(i => $"column{i}").ToList());
        var ordered = new List<KeyValuePair<string, object?>>();
        for (var i = 0; i < keys.Count; i++) ordered.Add(new(keys[i], i < cells.Count ? cells[i] : null));
        // A JSON object keeps the order the keys were written in
        return new OrderedRow(ordered);
    }

    private sealed class OrderedRow(List<KeyValuePair<string, object?>> pairs)
    {
        public string ToJson()
        {
            var node = new JsonObject();
            foreach (var (key, value) in pairs) node[key] = value == null ? null : JsonSerializer.SerializeToNode(value, JsonOptions);
            return node.ToJsonString(JsonOptions);
        }
    }

    private static string JsonOfRow(object row) => row is OrderedRow ordered ? ordered.ToJson() : JsonSerializer.Serialize(row, JsonOptions);

    private string CsvChunk(IReadOnlyList<string>? columns, IReadOnlyList<object> rows)
    {
        var text = new StringBuilder();
        var header = false;
        if (_csvColumns == null)
        {
            _csvColumns = columns?.ToList() ?? (rows.Count > 0 && !IsCells(rows[0]) ? KeysOf(rows[0]).ToList() : []);
            header = true;
            text.Append(string.Join(',', _csvColumns.Select(c => CsvField(GuardCsvText(c))))).Append("\r\n");
        }
        var names = _csvColumns;
        // CSV cannot change its columns midway: a later chunk is lined up under the first chunk's header by column name.
        // A column the header lacks is dropped, a column the chunk lacks is empty.
        var positions = !header && columns != null && !SameColumns(columns, names) ? PositionsUnder(names, columns) : null;
        foreach (var row in rows)
        {
            IEnumerable<object?> cells;
            if (IsCells(row))
            {
                var list = (IList)row;
                cells = positions != null ? positions.Select(at => at < 0 || at >= list.Count ? null : list[at]) : list.Cast<object?>();
            }
            else
            {
                cells = names.Select(name => TryGet(row, name, out var value) ? value : null);
            }
            text.Append(string.Join(',', cells.Select(c => CsvField(CsvText(c))))).Append("\r\n");
            _records++;
        }
        return text.ToString();
    }

    /// <summary>Writes a chunk of rows (array rows go with <paramref name="columns"/>, object rows carry their own keys).</summary>
    public async Task OnRowsAsync(IReadOnlyList<string>? columns, IReadOnlyList<object> rows, CancellationToken cancellationToken = default)
    {
        if (rows.Count == 0) return;
        var text = new StringBuilder();
        var keys = columns != null ? UniqueNames(columns) : null;
        switch (_format)
        {
            case DataExplorerExportFormat.Csv:
                if (!_started) text.Append(Bom);
                _started = true;
                text.Append(CsvChunk(columns, rows));
                break;
            case DataExplorerExportFormat.Ndjson:
                _started = true;
                foreach (var row in rows)
                {
                    text.Append(JsonOfRow(ObjectOf(keys, row))).Append('\n');
                    _records++;
                }
                break;
            default:
                if (!_started) text.Append('[');
                _started = true;
                foreach (var row in rows)
                {
                    text.Append(_records == 0 ? "\n" : ",\n").Append(JsonOfRow(ObjectOf(keys, row)));
                    _records++;
                }
                break;
        }
        await WriteAsync(text.ToString(), cancellationToken);
    }

    /// <summary>Writes what closes the file (the <c>]</c> of a JSON array) and flushes.</summary>
    public async Task EndAsync(CancellationToken cancellationToken = default)
    {
        if (_format == DataExplorerExportFormat.Csv && !_started) await WriteAsync(Bom, cancellationToken);
        else if (_format == DataExplorerExportFormat.Json) await WriteAsync(_started ? "\n]\n" : "[]\n", cancellationToken);
        await _output.FlushAsync(cancellationToken);
    }

    private Task WriteAsync(string text, CancellationToken cancellationToken) =>
        _output.WriteAsync(Utf8.GetBytes(text), cancellationToken).AsTask();
}

/// <summary>Formats numbers the way JavaScript's <c>String(number)</c> does, so a CSV cell reads the same on every server.</summary>
internal static class DataExplorerJsNumber
{
    public static string ToString(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value)) return string.Empty;
        if (value == Math.Floor(value) && Math.Abs(value) < 1e21) return value.ToString("0", CultureInfo.InvariantCulture);
        var text = value.ToString("R", CultureInfo.InvariantCulture);
        return text.Replace("E+", "e+").Replace("E-", "e-");
    }
}
