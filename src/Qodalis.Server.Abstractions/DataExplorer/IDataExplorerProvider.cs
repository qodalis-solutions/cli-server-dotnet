namespace Qodalis.Server.Abstractions.DataExplorer;

/// <summary>
/// Defines a provider that can execute queries and optionally introspect the schema of a data source.
/// </summary>
public interface IDataExplorerProvider
{
    /// <summary>
    /// The provider can only read, whatever the query (e.g. a read-only API), so the server skips its read-only
    /// query checks for read-only sources. Default <c>false</c>.
    /// </summary>
    bool ReadOnlyQueries => false;

    /// <summary>
    /// A table or column name quoted for this source's SQL, used when the server fixes the case of a name a query
    /// wrote without quotes (<see cref="DataExplorerProviderOptions.FixNameCase"/>). Default: double quotes (ANSI).
    /// </summary>
    /// <param name="name">The name as the schema spells it.</param>
    string QuoteName(string name) => $"\"{name.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// Executes a query against the data source.
    /// </summary>
    /// <param name="context">The execution context containing the query, parameters, and options.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The query result including rows, columns, and execution metadata.</returns>
    Task<DataExplorerResult> ExecuteAsync(
        DataExplorerExecutionContext context,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the schema of the data source, if supported. Returns <c>null</c> when schema introspection
    /// is not available.
    /// </summary>
    /// <param name="options">The provider options identifying the data source.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The schema result, or <c>null</c> if not supported.</returns>
    Task<DataExplorerSchemaResult?> GetSchemaAsync(
        DataExplorerProviderOptions options,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerSchemaResult?>(null);

    // ── Optional members of the data explorer workbench ─────────────────
    // A provider that implements none of them keeps working: the server derives what it can from GetSchemaAsync and
    // answers "not supported" for the rest. The default of each returns null (false for ExportRowsAsync), which means
    // "this provider does not implement it".

    /// <summary>
    /// What the provider can do beyond what the server derives from the members it implements (for example
    /// <see cref="DataExplorerCancelMode.Database"/> when the running query is stopped on the database). Default <c>null</c>.
    /// </summary>
    DataExplorerCapabilityHints? Capabilities => null;

    /// <summary>
    /// Lists the source's objects, one page. Without it the server lists them from <see cref="GetSchemaAsync"/>.
    /// Returns <c>null</c> when the provider does not implement it.
    /// </summary>
    /// <param name="request">The namespace, search text and paging.</param>
    /// <param name="context">The options and the row limit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerObjectListing?> ListObjectsAsync(
        DataExplorerObjectsRequest request,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerObjectListing?>(null);

    /// <summary>
    /// Finds one object by its exact name without listing the source (for a source with too many objects to list, such
    /// as Redis keys). The server prefers it to <see cref="ListObjectsAsync"/> when it resolves the name a client sent,
    /// and checks <c>AllowedObjects</c> on the result itself. Returns <c>null</c> when the provider does not implement
    /// it, and a lookup whose <see cref="DataExplorerObjectLookup.Object"/> is <c>null</c> when the source has no such
    /// object; the returned object's name must be the name asked for.
    /// </summary>
    /// <param name="name">The object name a client sent, as is (never trusted: do not splice it into a query).</param>
    /// <param name="context">The options and the row limit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerObjectLookup?> ResolveObjectAsync(
        string name,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerObjectLookup?>(null);

    /// <summary>
    /// Describes one object the source lists (fields, indexes, references, properties). Returns <c>null</c> when the
    /// provider does not implement it.
    /// </summary>
    /// <param name="obj">An object <see cref="ListObjectsAsync"/> or the schema returned.</param>
    /// <param name="context">The options and the row limit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerObjectDescription?> DescribeObjectAsync(
        DataExplorerObject obj,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerObjectDescription?>(null);

    /// <summary>
    /// Reads a page of an object's rows. The provider quotes names itself; <paramref name="fields"/> are the names
    /// <c>describe</c> lists, or <c>null</c> for all. Returns <c>null</c> when the provider does not implement it.
    /// </summary>
    /// <param name="obj">An object the source lists.</param>
    /// <param name="request">The paging and sort.</param>
    /// <param name="fields">The fields to read, or <c>null</c> for all.</param>
    /// <param name="context">The options and the row limit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerBrowseResult?> BrowseObjectAsync(
        DataExplorerObject obj,
        DataExplorerBrowseRequest request,
        IReadOnlyList<string>? fields,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerBrowseResult?>(null);

    /// <summary>
    /// Counts the rows of an object. Returns <c>null</c> when the provider does not implement it.
    /// </summary>
    /// <param name="obj">An object the source lists.</param>
    /// <param name="context">The options and the row limit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerObjectCount?> CountObjectAsync(
        DataExplorerObject obj,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerObjectCount?>(null);

    /// <summary>
    /// Explains a query without running it. Returns <c>null</c> when the provider does not implement it.
    /// </summary>
    /// <param name="context">The query to explain.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerPlanResult?> ExplainAsync(
        DataExplorerExecutionContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerPlanResult?>(null);

    /// <summary>
    /// Runs several statements of a script, one result set each, in order, stopping at the first failure. To report a
    /// failure, throw a <see cref="DataExplorerBatchException"/> holding the result sets of the statements that
    /// completed. Returns <c>null</c> when the provider does not implement it.
    /// </summary>
    /// <param name="context">The execution context (its query is the whole script).</param>
    /// <param name="statements">The statements, already split and checked by the server.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<List<DataExplorerResultSet>?> ExecuteBatchAsync(
        DataExplorerExecutionContext context,
        IReadOnlyList<string> statements,
        CancellationToken cancellationToken = default)
        => Task.FromResult<List<DataExplorerResultSet>?>(null);

    /// <summary>
    /// Lists the source's objects with their fields and every foreign key among them, for a diagram: ONE catalog query per
    /// kind of thing (tables and columns, keys, foreign keys), never a query per table. The answer is unfiltered and names
    /// the objects as <c>/objects</c> does; the server applies <c>AllowedObjects</c>, the namespace, the search text, the
    /// limit, the field cap and the masks. Returns <c>null</c> when the provider does not implement it.
    /// </summary>
    /// <param name="request">The namespace and search text the answer will be narrowed by.</param>
    /// <param name="context">The options and the row limit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerRelationsResult?> ListRelationsAsync(
        DataExplorerRelationsRequest request,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerRelationsResult?>(null);

    /// <summary>
    /// Tells who the source connects as and what that account may do (summary, per-object privileges, roles, the engine's own
    /// grants). A failure of one catalog call is reported as <c>unknown</c> plus a note
    /// (<see cref="DataExplorerAccessHelpers.AttemptAccessAsync{T}"/>), not thrown. Returns <c>null</c> when the provider does
    /// not implement it.
    /// </summary>
    /// <param name="request">The objects of the source and the <c>AllowedObjects</c> check, for a provider that needs them.</param>
    /// <param name="context">The options and the row limit.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    Task<DataExplorerAccessResult?> DescribeAccessAsync(
        DataExplorerAccessRequest request,
        DataExplorerOperationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult<DataExplorerAccessResult?>(null);

    /// <summary>
    /// Streams the rows of a query for an export, in chunks, instead of one capped result. Returns <c>false</c> when
    /// the provider does not implement it (the server then runs one <see cref="ExecuteAsync"/> with the export limit).
    /// </summary>
    /// <param name="context">The execution context; <see cref="DataExplorerExecutionContext.MaxRows"/> is the export limit.</param>
    /// <param name="onRows">Called with the columns and each chunk of rows.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns><c>true</c> when the provider streamed the rows.</returns>
    Task<bool> ExportRowsAsync(
        DataExplorerExecutionContext context,
        Func<List<string>?, List<object>, Task> onRows,
        CancellationToken cancellationToken = default)
        => Task.FromResult(false);
}
