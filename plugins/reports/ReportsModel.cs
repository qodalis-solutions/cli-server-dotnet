using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Qodalis.Server.Plugin.Reports;

/// <summary>
/// The model of the reports plugin: definitions, runs, chart data, exporters. Contract:
/// <c>web-cli/docs/superpowers/specs/2026-12-19-reports-plugin-design.md</c> (sections 2-8, 11). Kinds, types and formats are plain
/// strings, as on the wire (the validator names the faulty path, which a typed enum could not).
/// </summary>
public static partial class ReportsModel
{
    public static readonly string[] Buckets = ["hour", "day", "week", "month", "quarter", "year"];
    public static readonly string[] ColumnTypes = ["string", "number", "integer", "boolean", "date", "datetime", "duration"];
    public static readonly string[] ColumnFormats = ["number", "currency", "percent", "date", "datetime", "duration", "badge", "link", "bytes"];
    public static readonly string[] ParameterTypes = ["string", "number", "integer", "boolean", "date", "datetime", "dateRange", "enum", "multiEnum"];
    public static readonly string[] Dialects = ["postgres", "mssql", "mysql", "sqlite"];
    public static readonly string[] QueryOps = ["=", "!=", "<", "<=", ">", ">=", "in", "notIn", "contains", "startsWith", "endsWith", "isNull", "isNotNull", "between", "inRange"];

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]{0,63}\z", RegexOptions.CultureInvariant)]
    public static partial Regex IdPattern();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    public static partial Regex ParameterKeyPattern();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_]{0,63}\z", RegexOptions.CultureInvariant)]
    public static partial Regex DatasetIdPattern();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9_-]{0,63}\z", RegexOptions.CultureInvariant)]
    public static partial Regex BlockIdPattern();
}

/// <summary>JSON options of the reports wire format: camelCase, nulls left out of objects (not out of lists or maps).</summary>
public static class ReportsJson
{
    public static readonly JsonSerializerOptions Options = Create(false);
    public static readonly JsonSerializerOptions Indented = Create(true);

    private static JsonSerializerOptions Create(bool indented)
    {
        var o = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = indented,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        return o;
    }
}

// --- Definition (section 3) ---

public sealed class ReportEnumOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class ReportParameter
{
    /// <summary>Properties this server does not know are kept and written back (a definition round-trips through <c>GET /{id}/definition</c>).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string? Description { get; set; }
    public string Type { get; set; } = "string";
    public bool? Required { get; set; }
    /// <summary>dateRange: <c>{ from, to }</c> or a preset name.</summary>
    public JsonNode? Default { get; set; }
    /// <summary>number/integer; also min/max length for string.</summary>
    public double? Min { get; set; }
    public double? Max { get; set; }
    /// <summary>enum / multiEnum: a list of <see cref="ReportEnumOption"/>, or <c>{ dataset, value, label }</c> (the values of a dataset of the report).</summary>
    public JsonNode? Options { get; set; }

    /// <summary>The static options, or null when the options come from a dataset (or there are none).</summary>
    [JsonIgnore]
    public List<ReportEnumOption>? StaticOptions => Options is JsonArray a ? a.Select(o => new ReportEnumOption { Value = (string?)o?["value"] ?? "", Label = (string?)o?["label"] ?? "" }).ToList() : null;

    /// <summary>The <c>{ dataset, value, label }</c> of options taken from a dataset, else null.</summary>
    [JsonIgnore]
    public (string Dataset, string Value, string Label)? DatasetOptions => Options is JsonObject o ? ((string?)o["dataset"] ?? "", (string?)o["value"] ?? "", (string?)o["label"] ?? "") : null;
}

public sealed class ReportColumn
{
    /// <summary>Properties this server does not know are kept and written back (a definition round-trips through <c>GET /{id}/definition</c>).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
    public string Key { get; set; } = "";
    public string? Label { get; set; }
    public string Type { get; set; } = "string";
    public string? Format { get; set; }
    public int? Decimals { get; set; }
    public string? Currency { get; set; }
    public string? CurrencyColumn { get; set; }
    /// <summary>Kept for charts, not shown in tables.</summary>
    public bool? Hidden { get; set; }

    public ReportColumn Clone() => (ReportColumn)MemberwiseClone();
}

public sealed class ReportDatasetSource
{
    /// <summary>Properties this server does not know are kept and written back (a definition round-trips through <c>GET /{id}/definition</c>).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
    /// <summary>A data provider id (section 5a): <c>data-explorer</c>, <c>code</c>, or one a plugin adds.</summary>
    public string Provider { get; set; } = "";
    /// <summary>A source of that provider (a data explorer source name, a handler id, ...).</summary>
    public string Source { get; set; } = "";
    /// <summary>Free query in the provider's language (when the provider allows queries).</summary>
    public string? Query { get; set; }
    /// <summary>The visual builder (section 4; when the provider/source supports it).</summary>
    public ReportQueryModel? Model { get; set; }
    /// <summary>Provider-specific settings, validated by the provider.</summary>
    public JsonNode? Options { get; set; }
}

public sealed class ReportDataset
{
    /// <summary>Properties this server does not know are kept and written back (a definition round-trips through <c>GET /{id}/definition</c>).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
    public string Id { get; set; } = "";
    public ReportDatasetSource Source { get; set; } = new();
    /// <summary>Query parameter name to report parameter (<c>range.from</c>); default: the same names.</summary>
    public Dictionary<string, string>? Params { get; set; }
    public List<ReportColumn>? Columns { get; set; }
}

public sealed class ReportChartSeries
{
    public string Column { get; set; } = "";
    public string? Label { get; set; }
    public string? Aggregate { get; set; }
    public string? Kind { get; set; }
    public string? Axis { get; set; }
}

public sealed class ReportChart
{
    public string Kind { get; set; } = "line";
    public string X { get; set; } = "";
    public List<ReportChartSeries> Series { get; set; } = [];
    public string? SplitBy { get; set; }
    public string? Bucket { get; set; }
    public bool? Stacked { get; set; }
    public bool? Horizontal { get; set; }
    public bool? Percent { get; set; }
    public string? YFormat { get; set; }
    public string? Y2Format { get; set; }
    public int? Limit { get; set; }
}

public sealed class ReportSparkline
{
    public string X { get; set; } = "";
    public string? Bucket { get; set; }
}

public sealed class ReportSort
{
    public string Column { get; set; } = "";
    public bool? Desc { get; set; }
}

/// <summary>A block of a report; the fields in use depend on <see cref="Type"/> (<c>stat</c>, <c>table</c>, <c>chart</c>, <c>text</c>).</summary>
public sealed class ReportBlock
{
    /// <summary>Properties this server does not know are kept and written back (a definition round-trips through <c>GET /{id}/definition</c>).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
    public string Id { get; set; } = "";
    public int? Width { get; set; }
    public string? Title { get; set; }
    public string Type { get; set; } = "";
    public string? Dataset { get; set; }
    // stat
    public string? Value { get; set; }
    public string? Aggregate { get; set; }
    public string? Label { get; set; }
    public string? Format { get; set; }
    public string? Compare { get; set; }
    public ReportSparkline? Sparkline { get; set; }
    // table
    public List<string>? Columns { get; set; }
    public ReportSort? Sort { get; set; }
    public List<string>? Totals { get; set; }
    public int? PageSize { get; set; }
    // chart
    public ReportChart? Chart { get; set; }
    // text
    public string? Markdown { get; set; }
}

public sealed class ReportDefinition
{
    /// <summary>Properties this server does not know are kept and written back (a definition round-trips through <c>GET /{id}/definition</c>).</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? Category { get; set; }
    public string? Icon { get; set; }
    public string? RequiredPermission { get; set; }
    public List<ReportParameter> Parameters { get; set; } = [];
    public List<ReportDataset> Datasets { get; set; } = [];
    public List<ReportBlock> Blocks { get; set; } = [];
    /// <summary><c>code</c> or <c>ui</c>, set by the server.</summary>
    public string Origin { get; set; } = "ui";
    /// <summary>The definition source a <c>code</c> or seeded report came from (<c>code</c>, <c>plugins</c>, <c>files</c>, ...); null for a report made in the Console.</summary>
    public string? OriginSource { get; set; }
    /// <summary>The source's title (what the Console's badge says: "From &lt;title&gt;").</summary>
    public string? OriginTitle { get; set; }
    /// <summary>Where in that source: a file path (relative to the base folder), a configuration key or a URL without its query.</summary>
    public string? OriginDetail { get; set; }
    public int Version { get; set; } = 1;
    public string? CreatedAt { get; set; }
    public string? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

// --- Visual query builder (section 4) ---

public sealed class ReportQueryTable
{
    public string Table { get; set; } = "";
    public string? Schema { get; set; }
    public string? Alias { get; set; }
}

public sealed class ReportQueryOn
{
    public string? Left { get; set; }
    public string? Right { get; set; }
}

public sealed class ReportQueryJoin
{
    public string Table { get; set; } = "";
    public string? Schema { get; set; }
    public string Alias { get; set; } = "";
    /// <summary><c>inner</c> or <c>left</c>.</summary>
    public string Type { get; set; } = "";
    public List<ReportQueryOn> On { get; set; } = [];
}

public sealed class ReportQueryColumn
{
    public string Column { get; set; } = "";
    public string? As { get; set; }
    public string? Aggregate { get; set; }
    public string? Bucket { get; set; }
}

public sealed class ReportQueryCondition
{
    public string Column { get; set; } = "";
    public string Op { get; set; } = "";
    /// <summary>
    /// A literal or <c>{ param }</c>; <c>in</c>/<c>notIn</c>: an array or a multiEnum param; <c>between</c>: <c>[low, high]</c>;
    /// <c>inRange</c>: <c>{ param: 'range' }</c>. Undefined (not set) is told from a JSON <c>null</c> (a null element).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Value { get; set; }
}

public sealed class ReportQueryOrder
{
    public string Column { get; set; } = "";
    public bool? Desc { get; set; }
}

public sealed class ReportQueryModel
{
    public ReportQueryTable From { get; set; } = new();
    public List<ReportQueryJoin>? Joins { get; set; }
    public List<ReportQueryColumn> Columns { get; set; } = [];
    public List<ReportQueryCondition>? Where { get; set; }
    public List<ReportQueryOrder>? OrderBy { get; set; }
    public int? Limit { get; set; }
}

public sealed class SourceColumn
{
    public string Name { get; set; } = "";
    public string? Type { get; set; }
}

public sealed class SourceTable
{
    public string? Schema { get; set; }
    public string Name { get; set; } = "";
    public List<SourceColumn> Columns { get; set; } = [];
}

/// <summary>The part of a source's schema the compiler needs (tables and their columns).</summary>
public sealed class SourceSchema
{
    public List<SourceTable> Tables { get; set; } = [];
}

// --- Runs (section 5) ---

public sealed class ReportChartSeriesData
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Always written (null for an empty bucket of a line), not left out.</summary>
    public List<double?> Values { get; set; } = [];
    public string? Kind { get; set; }
    public string? Axis { get; set; }
}

public sealed class ReportChartData
{
    public string Kind { get; set; } = "line";
    /// <summary>x values in order (text or numbers); dates as ISO bucket starts.</summary>
    public List<object> Categories { get; set; } = [];
    /// <summary><c>category</c>, <c>date</c> or <c>number</c>.</summary>
    public string XType { get; set; } = "category";
    public List<ReportChartSeriesData> Series { get; set; } = [];
    /// <summary>Donut.</summary>
    public double? Total { get; set; }
    public bool? Truncated { get; set; }
}

public sealed class ReportDatasetError
{
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class ReportDatasetResult
{
    public List<ReportColumn> Columns { get; set; } = [];
    public List<object?[]> Rows { get; set; } = [];
    public int RowCount { get; set; }
    public bool Truncated { get; set; }
    public ReportDatasetError? Error { get; set; }
}

/// <summary>A stat: <c>value</c> always written, <c>previous</c>/<c>change</c> when the block compares (they may be null), <c>sparkline</c> when asked.</summary>
[JsonConverter(typeof(ReportStatConverter))]
public sealed class ReportStat
{
    public double? Value { get; set; }
    public bool Compared { get; set; }
    public double? Previous { get; set; }
    public double? Change { get; set; }
    public List<double>? Sparkline { get; set; }
}

internal sealed class ReportStatConverter : JsonConverter<ReportStat>
{
    public override ReportStat Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var e = doc.RootElement;
        var s = new ReportStat();
        double? Num(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
        s.Value = Num("value");
        if (e.TryGetProperty("previous", out _) || e.TryGetProperty("change", out _))
        {
            s.Compared = true;
            s.Previous = Num("previous");
            s.Change = Num("change");
        }
        if (e.TryGetProperty("sparkline", out var sp) && sp.ValueKind == JsonValueKind.Array) s.Sparkline = sp.EnumerateArray().Select(x => x.GetDouble()).ToList();
        return s;
    }

    public override void Write(Utf8JsonWriter writer, ReportStat value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        Num(writer, "value", value.Value);
        if (value.Compared)
        {
            Num(writer, "previous", value.Previous);
            Num(writer, "change", value.Change);
        }
        if (value.Sparkline != null)
        {
            writer.WritePropertyName("sparkline");
            writer.WriteStartArray();
            foreach (var d in value.Sparkline) writer.WriteNumberValue(d);
            writer.WriteEndArray();
        }
        writer.WriteEndObject();
    }

    private static void Num(Utf8JsonWriter w, string name, double? v)
    {
        if (v.HasValue) w.WriteNumber(name, v.Value);
        else w.WriteNull(name);
    }
}

public sealed class ReportFile
{
    public string Format { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public string CreatedAt { get; set; } = "";
}

/// <summary>A resolved dateRange value: ISO instants, <c>from</c> inclusive, <c>to</c> exclusive.</summary>
public sealed record ReportRange(string From, string To);

public sealed class ReportRun
{
    public string Id { get; set; } = "";
    public string ReportId { get; set; } = "";
    public int ReportVersion { get; set; }
    public string ReportTitle { get; set; } = "";
    /// <summary>Resolved (presets turned into <see cref="ReportRange"/>): strings, numbers, booleans, lists of text, ranges, nulls.</summary>
    public Dictionary<string, object?> Params { get; set; } = [];
    public string TimeZone { get; set; } = "UTC";
    /// <summary><c>completed</c>, <c>failed</c> or <c>partial</c>; <c>queued</c> and <c>running</c> while a run is handed to a worker (contract section 18).</summary>
    public string Status { get; set; } = "completed";
    public string StartedAt { get; set; } = "";
    public long Duration { get; set; }
    public string? User { get; set; }
    /// <summary><c>manual</c>, <c>schedule</c>, <c>api</c> or <c>export</c>.</summary>
    public string Trigger { get; set; } = "manual";
    public Dictionary<string, ReportDatasetResult> Datasets { get; set; } = [];
    public Dictionary<string, ReportChartData> Charts { get; set; } = [];
    public Dictionary<string, ReportStat> Stats { get; set; } = [];
    public Dictionary<string, string> Texts { get; set; } = [];
    public List<ReportFile> Files { get; set; } = [];
    /// <summary>Set when a stored run was reopened without its rows (section 6).</summary>
    public bool? RowsKept { get; set; }
}

// --- Data sources and exporters (sections 2, 8) ---

public sealed class ReportHandlerContext
{
    public string? User { get; init; }
    public CancellationToken Signal { get; init; }
    public int MaxRows { get; init; }
    public string TimeZone { get; init; } = "UTC";
    public IServiceProvider? Services { get; init; }
}

/// <summary>What a handler or an executor answers: rows as arrays (with <see cref="Columns"/>) or as objects (columns from the first object's keys).</summary>
public sealed class ExecutedDataset
{
    /// <summary>Column keys, or partial column descriptions (a key plus the type, label, ...).</summary>
    public List<ReportColumn>? Columns { get; set; }
    public IEnumerable<object?[]>? Rows { get; set; }
    public IEnumerable<IReadOnlyDictionary<string, object?>>? ObjectRows { get; set; }
    public bool Truncated { get; set; }

    public static ExecutedDataset Of(string[] columns, params object?[][] rows) => new() { Columns = columns.Select(c => new ReportColumn { Key = c, Type = "" }).ToList(), Rows = rows };
}

/// <summary>A code data source (<c>addDataSource</c>): <c>(params, context) =&gt; rows</c>.</summary>
public delegate Task<ExecutedDataset> ReportDataSourceHandler(IReadOnlyDictionary<string, object?> parameters, ReportHandlerContext context);

public sealed class ReportExportOptions : Dictionary<string, object?>
{
    /// <summary>csv: one dataset.</summary>
    public string? Dataset
    {
        get => this.GetValueOrDefault("dataset") is { } v && v.ToString() is { Length: > 0 } s ? s : null;
        set => this["dataset"] = value;
    }

    /// <summary>svg: one chart block.</summary>
    public string? Block
    {
        get => this.GetValueOrDefault("block") is { } v && v.ToString() is { Length: > 0 } s ? s : null;
        set => this["block"] = value;
    }

    /// <summary>csv: <c>comma</c> (default) or <c>semicolon</c>.</summary>
    public string? Separator
    {
        get => this.GetValueOrDefault("separator")?.ToString();
        set => this["separator"] = value;
    }
}

public interface IReportExporter
{
    string Format { get; }
    string Title { get; }
    string ContentType { get; }
    string Extension { get; }

    /// <summary>The content type and extension of one export when they depend on the options (csv: a zip of every dataset); null: the defaults.</summary>
    (string ContentType, string Extension)? Describe(ReportRun run, ReportExportOptions options) => null;

    Task<byte[]> ExportAsync(ReportRun run, ReportDefinition definition, ReportExportOptions options, CancellationToken cancellationToken = default);
}

// --- Errors (section 11) ---

/// <summary>An error with an HTTP status and a code; <see cref="Extra"/> is merged into the JSON body (<c>path</c>, <c>parameter</c>, <c>column</c>).</summary>
public sealed class ReportException : Exception
{
    private static readonly Dictionary<string, int> StatusOf = new()
    {
        ["not_found"] = 404,
        ["invalid_definition"] = 400,
        ["invalid_parameter"] = 400,
        ["unknown_column"] = 400,
        ["source_forbidden"] = 403,
        ["parameters_unsupported"] = 400,
        ["stale_version"] = 409,
        ["code_report"] = 409,
        ["id_taken"] = 409,
        ["jobs_unavailable"] = 409,
        ["source_error"] = 422,
        ["not_reloadable"] = 409,
        ["format_unavailable"] = 400,
        ["timeout"] = 504,
        ["dataset_failed"] = 500,
        ["interrupted"] = 500,
        ["no_worker"] = 504,
        ["schedule_running"] = 409,
        ["file_unavailable"] = 500,
    };

    public int Status { get; }
    public string Code { get; }
    public IReadOnlyDictionary<string, object?> Extra { get; }

    public ReportException(int status, string code, string message, IReadOnlyDictionary<string, object?>? extra = null) : base(message)
    {
        Status = status;
        Code = code;
        Extra = extra ?? new Dictionary<string, object?>();
    }

    /// <summary>The error with the status of its code.</summary>
    public static ReportException Of(string code, string message, params (string Key, object? Value)[] extra) =>
        new(StatusOf.GetValueOrDefault(code, 400), code, message, extra.ToDictionary(e => e.Key, e => e.Value));

    /// <summary><c>{ error, code, ...extra }</c> as the API answers.</summary>
    public Dictionary<string, object?> ToBody()
    {
        var body = new Dictionary<string, object?> { ["error"] = Message, ["code"] = Code };
        foreach (var (k, v) in Extra) body[k] = v;
        return body;
    }
}
