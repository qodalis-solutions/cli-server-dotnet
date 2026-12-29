using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.Helpers;

namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>
/// The query language used by a data explorer provider.
/// </summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerLanguage { Sql, Json, Shell, Graphql, Redis, Elasticsearch }

/// <summary>The SQL dialect of a <c>sql</c> source (what a query builder or report compiles to).</summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerDialect { Postgres, Mssql, Mysql, Sqlite }

/// <summary>
/// What a source does with <see cref="DataExplorerProviderOptions.MaskColumns"/> and <see cref="DataExplorerProviderOptions.DropColumns"/>
/// (wire values <c>off</c>, <c>results</c>, <c>strict</c>).
/// </summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerMaskingMode
{
    /// <summary>The rules are ignored everywhere (results, schema, describe, browse, export).</summary>
    Off,

    /// <summary>
    /// A convenience, not protection: no query text is refused for a mask or a drop, and a result column is masked or dropped by its NAME only (an alias or
    /// an expression returns the real value; a browse may sort by a masked field).
    /// </summary>
    Results,

    /// <summary>The default for a source with rules: the query text is checked too, so a masked or dropped column leaves the server only under its own name.</summary>
    Strict,
}

/// <summary>
/// The output format for data explorer query results.
/// </summary>
[JsonConverter(typeof(CamelCaseEnumConverter))]
public enum DataExplorerOutputFormat { Table, Json, Csv, Raw }

/// <summary>
/// Represents a predefined query template for a data explorer provider.
/// </summary>
public class DataExplorerTemplate
{
    /// <summary>Gets or sets the template display name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the query string for this template.</summary>
    public required string Query { get; set; }

    /// <summary>Gets or sets an optional description of what this template does.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets the default parameter values for this template.</summary>
    public Dictionary<string, object>? Parameters { get; set; }
}

/// <summary>
/// Describes a parameter accepted by a data explorer query.
/// </summary>
public class DataExplorerParameterDescriptor
{
    /// <summary>Gets or sets the parameter name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the parameter description.</summary>
    public string? Description { get; set; }

    /// <summary>Gets or sets whether this parameter is required.</summary>
    public bool Required { get; set; }

    /// <summary>Gets or sets the default value when the parameter is not provided.</summary>
    public object? DefaultValue { get; set; }
}

/// <summary>
/// Configuration options for a data explorer provider, including query language, timeouts, and templates.
/// </summary>
public class DataExplorerProviderOptions
{
    /// <summary>Gets or sets the unique name identifying this data source.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets a human-readable description of this data source.</summary>
    public required string Description { get; set; }

    /// <summary>Gets or sets the query language used by this provider.</summary>
    public DataExplorerLanguage Language { get; set; } = DataExplorerLanguage.Sql;

    /// <summary>Gets or sets the SQL dialect, for <c>sql</c> sources whose database is known (set by the PostgreSQL, SQL Server, MySQL and SQLite plugins).</summary>
    public DataExplorerDialect? Dialect { get; set; }

    /// <summary>Gets or sets the default output format for query results.</summary>
    public DataExplorerOutputFormat DefaultOutputFormat { get; set; } = DataExplorerOutputFormat.Table;

    /// <summary>Gets or sets the parameter descriptors accepted by this provider.</summary>
    public List<DataExplorerParameterDescriptor> Parameters { get; set; } = [];

    /// <summary>Gets or sets the predefined query templates.</summary>
    public List<DataExplorerTemplate> Templates { get; set; } = [];

    /// <summary>Gets or sets the query timeout in milliseconds. Default is 30000.</summary>
    public int Timeout { get; set; } = 30000;

    private int? _maxRows;

    /// <summary>
    /// Gets or sets the maximum number of rows returned. Reads 1000 until it is set; a source that never sets it has no cap of its own,
    /// so a trusted in-process call (the reports plugin) is not cut at 1000 (see <see cref="HasMaxRows"/>), while the API and MCP are.
    /// </summary>
    public int MaxRows
    {
        get => _maxRows ?? 1000;
        set => _maxRows = value;
    }

    /// <summary>Gets whether <see cref="MaxRows"/> was set to a limit (by the source's options or by a run that lowered it).</summary>
    public bool HasMaxRows => _maxRows is > 0;

    /// <summary>
    /// Permissions the caller must hold (all of them, besides <c>data:query</c>) to see and use the source.
    /// Ignored on an open server (no authentication provider).
    /// </summary>
    public List<string> RequiredPermissions { get; set; } = [];

    /// <summary>
    /// Queries may only read (default <c>true</c>): the server checks the query by language before the provider
    /// runs, and SQL providers run it in a read-only transaction. Set <c>false</c> for a source that must write.
    /// </summary>
    public bool ReadOnly { get; set; } = true;

    /// <summary>
    /// Glob patterns (<c>*</c> matches anything, case-insensitive) of the tables (<c>schema.table</c> or
    /// <c>table</c>), collections, Redis keys or Elasticsearch indices the source shows and accepts. Empty = all.
    /// Best effort: the database account's own permissions are the real boundary.
    /// </summary>
    public List<string> AllowedObjects { get; set; } = [];

    /// <summary>Glob patterns of column/field names whose values are replaced by <c>***</c> in results (<c>null</c> stays <c>null</c>).</summary>
    public List<string> MaskColumns { get; set; } = [];

    /// <summary>Glob patterns of columns/fields removed from results and from the schema.</summary>
    public List<string> DropColumns { get; set; } = [];

    /// <summary>
    /// What the source does with <see cref="MaskColumns"/> and <see cref="DropColumns"/>: <see cref="DataExplorerMaskingMode.Strict"/> (the default),
    /// <see cref="DataExplorerMaskingMode.Results"/> (result columns masked or dropped by name; query text never refused for a rule: a convenience, not protection)
    /// or <see cref="DataExplorerMaskingMode.Off"/> (the rules are ignored). <see cref="AllowedObjects"/> and read-only apply in all three. A value that is none of the three
    /// is a configuration error when the source is registered.
    /// </summary>
    public DataExplorerMaskingMode Masking { get; set; } = DataExplorerMaskingMode.Strict;

    /// <summary>Writes every execute to the audit log (event <c>data_query</c>) when the server has one. Default <c>true</c>.</summary>
    public bool Audit { get; set; } = true;

    /// <summary>At most <see cref="DataExplorerRateLimit.MaxQueries"/> executes per caller per window on this source; <c>null</c> = no limit.</summary>
    public DataExplorerRateLimit? RateLimit { get; set; }

    /// <summary>
    /// Permissions needed to export results (<c>json</c>/<c>csv</c> output in the web CLI); reported as
    /// <see cref="DataExplorerSourceInfo.CanExport"/>. Advisory: the table output shows the same rows.
    /// </summary>
    public List<string> ExportPermissions { get; set; } = [];

    /// <summary>
    /// A read-only SQL query that fails because a table or column without quotes does not exist (PostgreSQL folds
    /// such names to lower case) runs again with the name as the schema spells it, quoted
    /// (<c>select * from Users</c> runs as <c>select * from "Users"</c>), when exactly one visible name matches.
    /// <see cref="DataExplorerResult.ExecutedQuery"/> then shows the query that ran. Default <c>true</c>.
    /// </summary>
    public bool FixNameCase { get; set; } = true;

    /// <summary>
    /// What kind of database this is. <c>null</c> derives it from the language (sql: relational, json and shell:
    /// document, redis: keyvalue, elasticsearch: search, otherwise other).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerKind? Kind { get; set; }

    /// <summary>The words the source uses for its things. <c>null</c> derives them from the kind.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerTerms? Terms { get; set; }

    /// <summary>Gets or sets the most rows an export reads. Default is 100000.</summary>
    public int ExportMaxRows { get; set; } = 100000;

    /// <summary>Set <c>false</c> to switch the relations (diagram) capability off: the route then answers <c>not_supported</c>. Default <c>true</c>.</summary>
    public bool Relations { get; set; } = true;

    /// <summary>Set <c>false</c> to switch the access (the connection's permissions) capability off: the route then answers <c>not_supported</c>. Default <c>true</c>.</summary>
    public bool Access { get; set; } = true;

    /// <summary>A shallow copy (the lists are shared): used to tighten the options of a single run.</summary>
    /// <summary>
    /// Set to <c>code</c> by a plugin that registers the source its host's code options described: the server then keeps it <c>code</c> instead of marking it <c>plugin</c>.
    /// </summary>
    [JsonIgnore]
    public string? Origin { get; set; }

    public DataExplorerProviderOptions Clone() => (DataExplorerProviderOptions)MemberwiseClone();
}

/// <summary>
/// Rate limit of a data source: at most <see cref="MaxQueries"/> executes per caller (user id, or client address
/// when anonymous) per <see cref="WindowSeconds"/>.
/// </summary>
public class DataExplorerRateLimit
{
    /// <summary>Gets or sets the most executes allowed in a window.</summary>
    public int MaxQueries { get; set; }

    /// <summary>Gets or sets the window length in seconds.</summary>
    public int WindowSeconds { get; set; }
}

/// <summary>Why the server refused a data explorer query (<see cref="DataExplorerResult.ErrorCode"/>).</summary>
public static class DataExplorerErrorCodes
{
    /// <summary>The caller lacks a permission of the source (HTTP 403).</summary>
    public const string Forbidden = "forbidden";

    /// <summary>The caller is over the source's rate limit (HTTP 429).</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>The source is read-only and the query may write.</summary>
    public const string ReadOnly = "read_only";

    /// <summary>The query names an object outside the source's allowed objects.</summary>
    public const string ObjectNotAllowed = "object_not_allowed";

    /// <summary>
    /// The source masks or drops columns and the query names one other than as a plain item of the select list
    /// (or the result does not show it under its own name).
    /// </summary>
    public const string MaskedColumn = "masked_column";

    /// <summary>No source has that name.</summary>
    public const string UnknownSource = "unknown_source";

    /// <summary>The query uses a <c>@name</c> parameter that was not given (a failed result, like <c>read_only</c>).</summary>
    public const string MissingParameter = "missing_parameter";

    /// <summary>The run was cancelled by the caller.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>The run took longer than the source's timeout.</summary>
    public const string Timeout = "timeout";

    /// <summary>The statements change data and the caller has not confirmed them (see <see cref="DataExplorerResult.Confirmation"/>).</summary>
    public const string ConfirmationRequired = "confirmation_required";

    /// <summary>The operation takes one statement and the text holds several.</summary>
    public const string SingleStatement = "single_statement";

    /// <summary>The source or the operation does not support what was asked.</summary>
    public const string NotSupported = "not_supported";

    /// <summary>The object is not one the source lists.</summary>
    public const string UnknownObject = "unknown_object";

    /// <summary>A <c>requestId</c> of the same owner is still running (HTTP 409).</summary>
    public const string DuplicateRequest = "duplicate_request";

    /// <summary>The query text is longer than 100,000 characters (HTTP 413 on explain and export).</summary>
    public const string QueryTooLong = "query_too_long";

    /// <summary>A parameter's value does not fit the type the request named for it (<c>parameterTypes</c>), or the database cannot hold it.</summary>
    public const string InvalidParameter = "invalid_parameter";
}

/// <summary>
/// Thrown by a provider (or the parameter binding) for a failure with a stable code (<see cref="DataExplorerErrorCodes"/>):
/// the executor puts it in <see cref="DataExplorerResult.ErrorCode"/>.
/// </summary>
public class DataExplorerException(string message, string code) : Exception(message)
{
    /// <summary>The error code (<see cref="DataExplorerErrorCodes"/>).</summary>
    public string Code { get; } = code;
}

/// <summary>
/// Who runs a data explorer request, as the server knows it. <see cref="HasPermission"/> is <c>null</c> on an open
/// server (no authentication provider): permission options are then not enforced.
/// </summary>
public class DataExplorerCaller
{
    /// <summary>Gets or sets the id of the signed-in user.</summary>
    public string? UserId { get; set; }

    /// <summary>Gets or sets the name of the signed-in user.</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets the client address, for rate limiting anonymous callers and the audit log.</summary>
    public string? RemoteAddress { get; set; }

    /// <summary>Gets or sets the session of the caller, when known (audit log).</summary>
    public string? SessionId { get; set; }

    /// <summary>Gets or sets the id of the API token the request came with, when it came with one (it identifies the caller of a write confirmation).</summary>
    public string? TokenId { get; set; }

    /// <summary>Gets or sets the permission check; <c>null</c> when permissions are not enforced.</summary>
    public Func<string, bool>? HasPermission { get; set; }
}

/// <summary>
/// Provides the query, parameters, and options needed to execute a data explorer query.
/// </summary>
public class DataExplorerExecutionContext
{
    /// <summary>Gets or sets the query string to execute.</summary>
    public required string Query { get; set; }

    /// <summary>Gets or sets the query parameters.</summary>
    public Dictionary<string, object> Parameters { get; set; } = [];

    /// <summary>Gets or sets the provider options associated with this execution.</summary>
    public required DataExplorerProviderOptions Options { get; set; }

    private int? _maxRows;

    /// <summary>
    /// Gets or sets how many rows the provider reads at most: it reads <c>MaxRows + 1</c>, so the server can tell the
    /// result was cut. Defaults to <see cref="DataExplorerProviderOptions.MaxRows"/> of <see cref="Options"/>.
    /// </summary>
    public int MaxRows
    {
        get => _maxRows ?? Options.MaxRows;
        set => _maxRows = value;
    }
}

/// <summary>
/// Contains the result of a data explorer query execution, including rows, columns, and metadata.
/// </summary>
public class DataExplorerResult
{
    /// <summary>Gets or sets whether the query executed successfully.</summary>
    public bool Success { get; set; }

    /// <summary>Gets or sets the name of the data source that was queried.</summary>
    public required string Source { get; set; }

    /// <summary>Gets or sets the query language used.</summary>
    public DataExplorerLanguage Language { get; set; }

    /// <summary>Gets or sets the default output format for this result.</summary>
    public DataExplorerOutputFormat DefaultOutputFormat { get; set; }

    /// <summary>Gets or sets the query execution time in milliseconds.</summary>
    public long ExecutionTime { get; set; }

    /// <summary>Gets or sets the column names in the result set.</summary>
    public List<string>? Columns { get; set; }

    /// <summary>Gets or sets the result rows.</summary>
    public List<object>? Rows { get; set; }

    /// <summary>Gets or sets the total number of rows returned.</summary>
    public int RowCount { get; set; }

    /// <summary>Gets or sets whether the result was truncated due to the max rows limit.</summary>
    public bool Truncated { get; set; }

    /// <summary>Gets or sets the error message if the query failed.</summary>
    public string? Error { get; set; }

    /// <summary>The query as the server ran it, when it differs from the one sent (see <see cref="DataExplorerProviderOptions.FixNameCase"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExecutedQuery { get; set; }

    /// <summary>
    /// Why the server refused the query, when it did (see <see cref="DataExplorerErrorCodes"/>): <c>forbidden</c>
    /// (403), <c>rate_limited</c> (429), <c>read_only</c>, <c>object_not_allowed</c>, <c>masked_column</c>, <c>unknown_source</c>,
    /// <c>missing_parameter</c>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorCode { get; set; }

    /// <summary>
    /// The result sets, when the query ran several statements or one statement answered several sets (a provider's
    /// <c>ExecuteAsync</c> may return them itself); the top-level fields then describe the first.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DataExplorerResultSet>? Results { get; set; }

    /// <summary>Notices from the database (PostgreSQL <c>RAISE</c>, SQL Server <c>PRINT</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Messages { get; set; }

    /// <summary>Type of each column, parallel to <see cref="Columns"/>; <c>null</c> where unknown. Integers beyond 2^53 and decimals travel as strings and are named here.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string?>? ColumnTypes { get; set; }

    /// <summary>Rows a write changed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AffectedRows { get; set; }

    /// <summary>Set with the error code <c>confirmation_required</c>: the statements that change data, and the token that runs them (<see cref="DataExplorerExecuteRequest.ConfirmationToken"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerConfirmation? Confirmation { get; set; }
}

/// <summary>
/// Represents an incoming request to execute a data explorer query.
/// </summary>
public class DataExplorerExecuteRequest
{
    /// <summary>Gets or sets the target data source name.</summary>
    public required string Source { get; set; }

    /// <summary>Gets or sets the query string to execute.</summary>
    public required string Query { get; set; }

    /// <summary>Gets or sets optional query parameters.</summary>
    public Dictionary<string, object>? Parameters { get; set; }

    /// <summary>Names this run so a cancel request can stop it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestId { get; set; }

    /// <summary>
    /// Which statement of a script to run: the text <c>"all"</c> (default) or the 0-based index. Holds a
    /// <see cref="System.Text.Json.JsonElement"/> after model binding.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Statement { get; set; }

    /// <summary>Deprecated and ignored: a statement that changes data runs only with <see cref="ConfirmationToken"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ConfirmWrites { get; set; }

    /// <summary>Deprecated and ignored: a statement that changes data runs only with <see cref="ConfirmationToken"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Confirmed { get; set; }

    /// <summary>
    /// The <c>confirmation.token</c> of the <c>confirmation_required</c> answer for exactly this source, text, parameters and caller:
    /// single use, valid for 5 minutes. Without a valid one a statement that changes data is not run.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ConfirmationToken { get; set; }

    /// <summary>
    /// The type of a parameter, by name (<c>text</c>, <c>integer</c>, <c>decimal</c>, <c>number</c>, <c>boolean</c>, <c>date</c>,
    /// <c>datetime</c>, <c>null</c>, <c>json</c>). A string value of an <c>integer</c>, <c>decimal</c> or <c>number</c> parameter is
    /// bound as an exact numeric, so a number a double cannot hold keeps every digit.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ParameterTypes { get; set; }
}

/// <summary>
/// Describes an available data explorer source, including its language, templates, and parameters.
/// </summary>
public class DataExplorerSourceInfo
{
    /// <summary>Gets or sets the data source name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the data source description.</summary>
    public required string Description { get; set; }

    /// <summary>Gets or sets the query language.</summary>
    public DataExplorerLanguage Language { get; set; }

    /// <summary>Gets or sets the SQL dialect, when the source's plugin says it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerDialect? Dialect { get; set; }

    /// <summary>Gets or sets the default output format.</summary>
    public DataExplorerOutputFormat DefaultOutputFormat { get; set; }

    /// <summary>Gets or sets the available query templates.</summary>
    public List<DataExplorerTemplate> Templates { get; set; } = [];

    /// <summary>Gets or sets the accepted query parameters.</summary>
    public List<DataExplorerParameterDescriptor> Parameters { get; set; } = [];

    /// <summary>Gets or sets whether queries may only read.</summary>
    public bool ReadOnly { get; set; }

    /// <summary>Gets or sets whether the caller may export results (<c>json</c>/<c>csv</c>).</summary>
    public bool CanExport { get; set; }

    /// <summary>Gets or sets what kind of database this is.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerKind? Kind { get; set; }

    /// <summary>Gets or sets the words the source uses for its things.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerTerms? Terms { get; set; }

    /// <summary>Gets or sets what the source can do for this caller.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerCapabilities? Capabilities { get; set; }

    /// <summary>Gets or sets the most rows a query returns on this source.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxRows { get; set; }

    /// <summary>Gets or sets the masking mode in effect (<c>off</c>, <c>results</c>, <c>strict</c>); only present for a source that has mask or drop rules.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DataExplorerMaskingMode? Masking { get; set; }

    /// <summary>Gets or sets the source type that opens it (<c>postgres</c>), when it has one: stored sources and those of a provider plugin.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Type { get; set; }

    /// <summary>Gets or sets where the source comes from: <c>stored</c> (made at run time), <c>code</c> (the host declared it), <c>plugin</c> (a plugin's own settings).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; set; }
}

/// <summary>
/// Describes a column in a data explorer schema.
/// </summary>
public class DataExplorerSchemaColumn
{
    /// <summary>Gets or sets the column name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the column data type.</summary>
    public required string Type { get; set; }

    /// <summary>Gets or sets whether the column allows null values.</summary>
    public bool Nullable { get; set; }

    /// <summary>Gets or sets whether this column is a primary key.</summary>
    public bool PrimaryKey { get; set; }
}

/// <summary>
/// Describes a table or collection in a data explorer schema.
/// </summary>
public class DataExplorerSchemaTable
{
    /// <summary>Gets or sets the table name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the table type (e.g., "table", "view", "collection").</summary>
    public required string Type { get; set; }

    /// <summary>Gets or sets the columns belonging to this table.</summary>
    public List<DataExplorerSchemaColumn> Columns { get; set; } = [];

    /// <summary>Gets or sets the schema or database the table belongs to, when the source has that level.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Namespace { get; set; }
}

/// <summary>
/// Contains the schema introspection result for a data explorer source.
/// </summary>
public class DataExplorerSchemaResult
{
    /// <summary>Gets or sets the data source name.</summary>
    public required string Source { get; set; }

    /// <summary>Gets or sets the tables discovered in the schema.</summary>
    public List<DataExplorerSchemaTable> Tables { get; set; } = [];
}
