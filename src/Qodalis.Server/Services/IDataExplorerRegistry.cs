using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Services;

/// <summary>
/// Provides read-only access to registered data explorer providers and their metadata.
/// </summary>
public interface IDataExplorerRegistry
{
    /// <summary>
    /// Gets a registered provider and its options by source name.
    /// </summary>
    /// <param name="name">The data source name.</param>
    /// <returns>The provider and options tuple, or <c>null</c> if not found.</returns>
    (IDataExplorerProvider Provider, DataExplorerProviderOptions Options)? Get(string name);

    /// <summary>
    /// Returns metadata for all registered data sources.
    /// </summary>
    /// <returns>A list of data source information objects.</returns>
    List<DataExplorerSourceInfo> GetSources();

    /// <summary>
    /// Returns metadata for the data sources <paramref name="caller"/> may use (their <c>RequiredPermissions</c>),
    /// with <see cref="DataExplorerSourceInfo.CanExport"/> for that caller. Every source without a caller.
    /// </summary>
    /// <param name="caller">Who asks; <c>null</c> for trusted code.</param>
    /// <returns>A list of data source information objects.</returns>
    List<DataExplorerSourceInfo> GetSources(DataExplorerCaller? caller);

    /// <summary>
    /// Like <see cref="GetSources(DataExplorerCaller?)"/> with what the server knows about saved queries (the registry
    /// does not hold the store): their capabilities say whether the store exists and whether the caller manages shared queries.
    /// </summary>
    /// <param name="caller">Who asks; <c>null</c> for trusted code.</param>
    /// <param name="extras">What the server knows about saved queries.</param>
    List<DataExplorerSourceInfo> GetSources(DataExplorerCaller? caller, DataExplorerCapabilityExtras extras) => GetSources(caller);

    /// <summary>The names of every registered source (including the ones the caller may not use).</summary>
    IReadOnlyList<string> Names() => GetSources().Select(s => s.Name).ToList();
}
