namespace Qodalis.Cli.Abstractions.DataExplorer;

/// <summary>A data explorer source as plugins see it.</summary>
public sealed class CliDataExplorerSource
{
    /// <summary>Source name, as <see cref="ICliDataExplorerService.ExecuteAsync"/> and <see cref="ICliDataExplorerService.SchemaAsync"/> take it.</summary>
    public required string Name { get; init; }

    /// <summary>The query language.</summary>
    public DataExplorerLanguage Language { get; init; }

    /// <summary>The SQL dialect, when the source's plugin says it.</summary>
    public DataExplorerDialect? Dialect { get; init; }

    /// <summary>Always <c>true</c> for what this service runs: it never writes, whatever the source's own setting.</summary>
    public bool ReadOnly { get; init; } = true;

    /// <summary>The source's description.</summary>
    public string Description { get; init; } = string.Empty;
}

/// <summary>A query run through <see cref="ICliDataExplorerService.ExecuteAsync"/>.</summary>
public sealed class CliDataExplorerRequest
{
    /// <summary>The source's name.</summary>
    public required string Source { get; init; }

    /// <summary>The query (SQL sources: <c>@name</c> marks a parameter, see <see cref="DataExplorerParameterBinder"/>).</summary>
    public required string Query { get; init; }

    /// <summary>Parameter values by name.</summary>
    public Dictionary<string, object>? Parameters { get; init; }

    /// <summary>At most this many rows. Can only lower the source's own cap.</summary>
    public int? MaxRows { get; init; }

    /// <summary>Gives up after this long. Can only lower the source's own timeout.</summary>
    public int? TimeoutMs { get; init; }

    /// <summary>Who asks (permissions, rate limit, audit); <c>null</c> for trusted code (the plugin's own access).</summary>
    public DataExplorerCaller? Caller { get; init; }

    /// <summary>Who runs it, for the audit entry's metadata (e.g. <c>reports</c>).</summary>
    public string? Origin { get; init; }
}

/// <summary>
/// What the server shares with plugins (DI: <c>sp.GetRequiredService&lt;ICliDataExplorerService&gt;()</c>): the data
/// explorer's sources and a read-only <see cref="ExecuteAsync"/> that goes through the same executor as the HTTP API
/// (permissions, rate limit, read-only check, allowed objects, masking, row cap and audit). It exists from the start,
/// also with no source, and reads the sources when called: a plugin checks <c>Sources().Count</c>, not the service's presence.
/// </summary>
public interface ICliDataExplorerService
{
    /// <summary>The sources now registered (every one, whatever the caller: see <see cref="CanQuery"/>).</summary>
    IReadOnlyList<CliDataExplorerSource> Sources();

    /// <summary>The source's schema as its callers see it (allowed objects, without dropped columns).</summary>
    /// <exception cref="InvalidOperationException">The source is unknown or has no schema support.</exception>
    Task<DataExplorerSchemaResult> SchemaAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Runs a query, read-only. Never throws for a failed, refused or cancelled query: the result says it
    /// (<c>Success</c>, <c>Error</c>, <c>ErrorCode</c>: <c>forbidden</c>, <c>read_only</c>, <c>missing_parameter</c>, ...).
    /// </summary>
    Task<DataExplorerResult> ExecuteAsync(CliDataExplorerRequest request, CancellationToken cancellationToken = default);

    /// <summary>Whether the caller may query the source: the check the API makes (<c>data:query</c> and the source's <c>RequiredPermissions</c>).</summary>
    bool CanQuery(DataExplorerCaller caller, string source);
}
