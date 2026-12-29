using System.Text.Json.Serialization;
using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>What a structured operation answers: its data, or the refusal or failure. Operations never throw.</summary>
/// <typeparam name="T">The data of a successful answer.</typeparam>
public sealed class DataExplorerOperationResult<T> where T : class
{
    /// <summary>Gets whether the operation succeeded.</summary>
    public bool Success { get; init; }

    /// <summary>Gets the data of a successful answer.</summary>
    public T? Value { get; init; }

    /// <summary>Gets the source name.</summary>
    public string Source { get; init; } = string.Empty;

    /// <summary>Gets the error of a failed answer.</summary>
    public string? Error { get; init; }

    /// <summary>Gets why the operation was refused, when it has a stable code (<see cref="DataExplorerErrorCodes"/>).</summary>
    public string? ErrorCode { get; init; }

    /// <summary>A successful answer.</summary>
    public static DataExplorerOperationResult<T> Ok(string source, T value) => new() { Success = true, Source = source, Value = value };

    /// <summary>A refused or failed answer.</summary>
    public static DataExplorerOperationResult<T> Fail(string source, string error, string? errorCode = null) =>
        new() { Success = false, Source = source, Error = error, ErrorCode = errorCode };

    /// <summary>The same failure for another data type.</summary>
    public DataExplorerOperationResult<TOther> FailureAs<TOther>() where TOther : class => DataExplorerOperationResult<TOther>.Fail(Source, Error ?? string.Empty, ErrorCode);
}

/// <summary>A browse request as the route passes it: the browse fields and the id that names the run for <c>/cancel</c>.</summary>
public class DataExplorerBrowseCall : DataExplorerBrowseRequest
{
    /// <summary>Gets or sets the id that names the run for <c>POST /cancel</c>.</summary>
    public string? RequestId { get; set; }
}

/// <summary>The answer of <c>POST /objects/browse</c>: a page of rows with the source and the flags the route's answer carries.</summary>
public class DataExplorerBrowseAnswer : DataExplorerBrowseResult
{
    /// <summary>Gets or sets whether the browse succeeded (always <c>true</c> in an answer).</summary>
    public bool Success { get; set; } = true;

    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the error; always <c>null</c> in an answer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Error { get; set; }
}

/// <summary>The answer of <c>POST /objects/count</c>.</summary>
public class DataExplorerCountResult
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the object name.</summary>
    public string Object { get; set; } = string.Empty;

    /// <summary>Gets or sets the number of rows.</summary>
    public long Count { get; set; }

    /// <summary>Gets or sets whether the count is an estimate.</summary>
    public bool Estimated { get; set; }
}

/// <summary>A request to explain a query.</summary>
public class DataExplorerExplainRequest
{
    /// <summary>Gets or sets the source name.</summary>
    public required string Source { get; set; }

    /// <summary>Gets or sets the query text; <c>null</c> when the client sent none.</summary>
    public string? Query { get; set; }

    /// <summary>Gets or sets the query parameters.</summary>
    public Dictionary<string, object>? Parameters { get; set; }

    /// <summary>The type of a parameter, by name (see <see cref="DataExplorerExecuteRequest.ParameterTypes"/>).</summary>
    public Dictionary<string, string>? ParameterTypes { get; set; }

    /// <summary>Gets or sets the id that names the run for <c>POST /cancel</c>.</summary>
    public string? RequestId { get; set; }
}

/// <summary>A request to export: exactly one of <see cref="Query"/> and <see cref="Object"/>.</summary>
public class DataExplorerExportRequest
{
    /// <summary>Gets or sets the source name.</summary>
    public required string Source { get; set; }

    /// <summary>Gets or sets the query to export.</summary>
    public string? Query { get; set; }

    /// <summary>Gets or sets the query parameters.</summary>
    public Dictionary<string, object>? Parameters { get; set; }

    /// <summary>The type of a parameter, by name (see <see cref="DataExplorerExecuteRequest.ParameterTypes"/>).</summary>
    public Dictionary<string, string>? ParameterTypes { get; set; }

    /// <summary>Gets or sets the object to export.</summary>
    public string? Object { get; set; }

    /// <summary>Gets or sets the id that names the run for <c>POST /cancel</c>.</summary>
    public string? RequestId { get; set; }
}

/// <summary>What an export did: the rows sent, and whether the source's <c>ExportMaxRows</c> cut it.</summary>
public class DataExplorerExportResult
{
    /// <summary>Gets or sets the source name.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Gets or sets the rows sent.</summary>
    public int Rows { get; set; }

    /// <summary>Gets or sets whether the export stopped at the limit with more rows available.</summary>
    public bool Truncated { get; set; }
}

/// <summary>Receives the rows of an export: the columns (<c>null</c> for document rows) and one chunk of rows.</summary>
/// <param name="columns">The column names, or <c>null</c> when the rows are objects.</param>
/// <param name="rows">The rows.</param>
public delegate Task DataExplorerExportSink(IReadOnlyList<string>? columns, IReadOnlyList<object> rows);

/// <summary><c>GET /relations</c> request: the filters and the most objects the answer holds (default 200, at most 500).</summary>
public class DataExplorerRelationsCall
{
    /// <summary>Gets or sets the schema or database to read.</summary>
    public string? Namespace { get; set; }

    /// <summary>Gets or sets the case-insensitive text an object's name contains.</summary>
    public string? Q { get; set; }

    /// <summary>Gets or sets the most objects the answer holds; <c>null</c> is <see cref="DataExplorerRelationLimits.DefaultLimit"/>.</summary>
    public int? Limit { get; set; }
}

/// <summary><c>GET /access</c> request: the page of the per-object list, a text its objects' names contain, and whether to skip the cache.</summary>
public class DataExplorerAccessCall
{
    /// <summary>Gets or sets the 1-based page of the per-object list.</summary>
    public int? Page { get; set; }

    /// <summary>Gets or sets the page size.</summary>
    public int? Size { get; set; }

    /// <summary>Gets or sets the case-insensitive text an object's name contains.</summary>
    public string? Q { get; set; }

    /// <summary>Gets or sets whether to read the account again instead of using the 60 second cache.</summary>
    public bool Refresh { get; set; }
}

/// <summary>
/// The structured operations of the data explorer (objects, describe, browse, count, explain, export) and the running
/// requests <c>POST /cancel</c> stops. Every operation passes the same steps a query does: the source's permissions,
/// the rate limit, the request's id, then its own checks, the provider call under the timeout and token, the row cap,
/// the column policy and the audit entry. Operations never throw: a refusal or failure is in the result.
/// </summary>
public interface IDataExplorerWorkbench
{
    /// <summary>The requests that are running, by the id the client gave them.</summary>
    DataExplorerRunningRequests Running { get; }

    /// <summary>One page of the source's objects (not counted against the rate limit).</summary>
    Task<DataExplorerOperationResult<DataExplorerObjectsPage>> ListObjectsAsync(string source, DataExplorerObjectsRequest request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default);

    /// <summary>Describes one object the source lists.</summary>
    Task<DataExplorerOperationResult<DataExplorerObjectDetails>> DescribeObjectAsync(string source, string objectName, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default);

    /// <summary>A page of an object's rows.</summary>
    Task<DataExplorerOperationResult<DataExplorerBrowseAnswer>> BrowseObjectAsync(string source, DataExplorerBrowseCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default);

    /// <summary>Counts the rows of an object.</summary>
    Task<DataExplorerOperationResult<DataExplorerCountResult>> CountObjectAsync(string source, string objectName, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default);

    /// <summary>The plan of a query, without running it.</summary>
    Task<DataExplorerOperationResult<DataExplorerPlan>> ExplainAsync(DataExplorerExplainRequest request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The objects of a source with their fields and the foreign keys among them, for a diagram: only what the caller may
    /// see (<c>AllowedObjects</c>, masked and dropped columns left out), at most the limit.
    /// </summary>
    Task<DataExplorerOperationResult<DataExplorerRelations>> ListRelationsAsync(string source, DataExplorerRelationsCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Who the source connects as and what that account may do (kept 60 seconds per source). <c>Grants</c> and <c>Roles</c> are left
    /// out unless the caller holds <c>data:manage</c>.
    /// </summary>
    Task<DataExplorerOperationResult<DataExplorerAccess>> DescribeAccessAsync(string source, DataExplorerAccessCall request, DataExplorerCaller? caller = null, DataExplorerRunOptions? run = null, CancellationToken cancellationToken = default);

    /// <summary>Streams the rows of a query or an object to <paramref name="sink"/>, up to the source's <c>ExportMaxRows</c>.</summary>
    Task<DataExplorerOperationResult<DataExplorerExportResult>> ExportRowsAsync(DataExplorerExportRequest request, DataExplorerCaller? caller, DataExplorerRunOptions? run, DataExplorerExportSink sink, CancellationToken cancellationToken = default);
}
