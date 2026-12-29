using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>
/// The <see cref="IQdDataExplorerService"/> plugins get from DI: the sources, their schemas and a read-only
/// <see cref="ExecuteAsync"/> through the API's executor (<see cref="IDataExplorerExecutorService"/>).
/// </summary>
public sealed class DataExplorerService(IDataExplorerRegistry registry, IDataExplorerExecutorService executor) : IQdDataExplorerService
{
    /// <summary>The permission the API asks for besides a source's own (an open server has no caller permissions to check).</summary>
    public const string QueryPermission = "data:query";

    /// <inheritdoc />
    public IReadOnlyList<QdDataExplorerSource> Sources() => registry.GetSources().Select(s => new QdDataExplorerSource
    {
        Name = s.Name,
        Language = s.Language,
        Dialect = s.Dialect,
        ReadOnly = true,
        Description = s.Description,
    }).ToList();

    /// <inheritdoc />
    public async Task<DataExplorerSchemaResult> SchemaAsync(string name, CancellationToken cancellationToken = default)
    {
        var entry = registry.Get(name) ?? throw new InvalidOperationException($"Unknown data source: '{name}'");
        var schema = await entry.Provider.GetSchemaAsync(entry.Options, cancellationToken)
            ?? throw new InvalidOperationException($"Data source '{name}' has no schema support");
        return DataExplorerPolicy.FilterSchema(schema, entry.Options);
    }

    /// <inheritdoc />
    public async Task<DataExplorerResult> ExecuteAsync(QdDataExplorerRequest request, CancellationToken cancellationToken = default)
    {
        var run = new DataExplorerRunOptions
        {
            ReadOnly = true,
            MaxRows = request.MaxRows,
            TimeoutMs = request.TimeoutMs,
            Trusted = request.Caller == null,
            Origin = request.Origin,
        };
        try
        {
            return await executor.ExecuteAsync(
                new DataExplorerExecuteRequest { Source = request.Source, Query = request.Query, Parameters = request.Parameters },
                request.Caller, run, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The shape of every failed result: rows an empty array, columns null (as the executor answers a refusal)
            return new DataExplorerResult { Success = false, Source = request.Source, Rows = [], Error = "Query cancelled", ErrorCode = DataExplorerErrorCodes.Cancelled };
        }
    }

    /// <inheritdoc />
    public bool CanQuery(DataExplorerCaller caller, string source)
    {
        if (registry.Get(source) is not { } entry) return false;
        if (caller.HasPermission != null && !caller.HasPermission(QueryPermission)) return false;
        return DataExplorerPolicy.MissingPermissions(entry.Options.RequiredPermissions, caller).Count == 0;
    }
}
