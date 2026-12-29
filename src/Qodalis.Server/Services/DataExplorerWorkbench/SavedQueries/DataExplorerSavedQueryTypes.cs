using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Qodalis.Server.Services;

/// <summary>A saved query as the API answers it.</summary>
public class DataExplorerSavedQuery
{
    /// <summary>Gets or sets the id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the description.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Gets or sets the source it is for, or <c>null</c> for any source of its <see cref="Language"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Source { get; set; }

    /// <summary>Gets or sets the query language (<c>sql</c>, <c>shell</c>, <c>redis</c>, ...).</summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>Gets or sets the query text.</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>Gets or sets the parameters; absent when the query has none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonObject? Parameters { get; set; }

    /// <summary>Gets or sets whether other users see it.</summary>
    public bool Shared { get; set; }

    /// <summary>Gets or sets the id of the owner.</summary>
    public string OwnerId { get; set; } = string.Empty;

    /// <summary>Gets or sets the name of the owner.</summary>
    public string OwnerName { get; set; } = string.Empty;

    /// <summary>Gets or sets the creation time, ISO 8601 UTC.</summary>
    public string CreatedAt { get; set; } = string.Empty;

    /// <summary>Gets or sets the time of the last change, ISO 8601 UTC.</summary>
    public string UpdatedAt { get; set; } = string.Empty;

    /// <summary>Gets or sets the version: starts at 1 and grows by 1 with every update.</summary>
    public int Version { get; set; }

    /// <summary>A copy a caller may keep (stores never hand out their own objects).</summary>
    public DataExplorerSavedQuery Copy()
    {
        var copy = (DataExplorerSavedQuery)MemberwiseClone();
        copy.Parameters = Parameters?.DeepClone().AsObject();
        return copy;
    }
}

/// <summary>What a person writes: the fields of a saved query they can change.</summary>
public class DataExplorerSavedQueryInput
{
    /// <summary>Gets or sets the name.</summary>
    public required string Name { get; set; }

    /// <summary>Gets or sets the description.</summary>
    public string Description { get; set; } = string.Empty;

    /// <summary>Gets or sets the source, or <c>null</c> for any source of the language.</summary>
    public string? Source { get; set; }

    /// <summary>Gets or sets the language.</summary>
    public required string Language { get; set; }

    /// <summary>Gets or sets the query text.</summary>
    public required string Query { get; set; }

    /// <summary>Gets or sets the parameters.</summary>
    public JsonObject? Parameters { get; set; }

    /// <summary>Gets or sets whether other users see it.</summary>
    public bool Shared { get; set; }
}

/// <summary>Who owns a query.</summary>
/// <param name="Id">The id.</param>
/// <param name="Name">The name.</param>
public sealed record DataExplorerSavedQueryOwner(string Id, string Name);

/// <summary>Which queries a caller may see (computed by the service from the caller's permissions and the sources).</summary>
public class DataExplorerSavedQueryVisibility
{
    /// <summary>Gets or sets the caller; their own queries are always visible.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Gets or sets whether the caller holds <c>data:manage</c> (or the server is open).</summary>
    public bool Manage { get; set; }

    /// <summary>Gets or sets the names of the sources the caller may use.</summary>
    public List<string> Sources { get; set; } = [];

    /// <summary>Gets or sets the names of every registered source (a shared query of another source is an orphan).</summary>
    public List<string> KnownSources { get; set; } = [];

    /// <summary>Gets or sets the languages of the sources the caller may use.</summary>
    public List<string> Languages { get; set; } = [];

    /// <summary>Whether a shared query is visible to the caller by its source or language.</summary>
    public bool SharedVisible(DataExplorerSavedQuery record)
    {
        if (!record.Shared) return false;
        if (record.Source == null) return Languages.Contains(record.Language);
        return Sources.Contains(record.Source) || (Manage && !KnownSources.Contains(record.Source));
    }

    /// <summary>Whether the caller may see the query at all.</summary>
    public bool CanSee(DataExplorerSavedQuery record) => record.OwnerId == UserId || SharedVisible(record);
}

/// <summary>The scopes of a list: the caller's own queries, the shared ones, or both.</summary>
public enum DataExplorerSavedQueryScope { Mine, Shared, All }

/// <summary>A list request: the visibility plus the client's narrowing and paging.</summary>
public class DataExplorerSavedQueryFilter : DataExplorerSavedQueryVisibility
{
    /// <summary>Gets or sets the source: only queries for it, plus the any-source ones of <see cref="SourceLanguage"/>.</summary>
    public string? Source { get; set; }

    /// <summary>Gets or sets the language of <see cref="Source"/>.</summary>
    public string? SourceLanguage { get; set; }

    /// <summary>Gets or sets the case-insensitive text of the name or description.</summary>
    public string? Q { get; set; }

    /// <summary>Gets or sets the scope.</summary>
    public DataExplorerSavedQueryScope Scope { get; set; } = DataExplorerSavedQueryScope.All;

    /// <summary>Gets or sets the 1-based page.</summary>
    public int Page { get; set; } = 1;

    /// <summary>Gets or sets the page size.</summary>
    public int Size { get; set; } = 20;

    /// <summary>Whether a record passes the filter (the rule a database store writes in SQL).</summary>
    public bool Matches(DataExplorerSavedQuery record)
    {
        var own = record.OwnerId == UserId;
        var inScope = Scope switch
        {
            DataExplorerSavedQueryScope.Mine => own,
            DataExplorerSavedQueryScope.Shared => record.Shared && (own || SharedVisible(record)),
            _ => own || SharedVisible(record),
        };
        if (!inScope) return false;
        if (Source != null && !(record.Source == Source || (record.Source == null && SourceLanguage != null && record.Language == SourceLanguage))) return false;
        if (!string.IsNullOrEmpty(Q))
        {
            var needle = Q.ToLowerInvariant();
            if (!record.Name.ToLowerInvariant().Contains(needle, StringComparison.Ordinal) && !record.Description.ToLowerInvariant().Contains(needle, StringComparison.Ordinal)) return false;
        }
        return true;
    }
}

/// <summary>The outcome of an update.</summary>
public sealed class DataExplorerSavedQueryUpdate
{
    private DataExplorerSavedQueryUpdate() { }

    /// <summary>Gets whether the update was applied.</summary>
    public bool Ok { get; private init; }

    /// <summary>Gets <c>true</c> when the query does not exist (any more).</summary>
    public bool Missing { get; private init; }

    /// <summary>Gets the updated query when <see cref="Ok"/>; the stored one on a version conflict.</summary>
    public DataExplorerSavedQuery? Query { get; private init; }

    /// <summary>The query as stored after the update.</summary>
    public static DataExplorerSavedQueryUpdate Updated(DataExplorerSavedQuery query) => new() { Ok = true, Query = query };

    /// <summary>No such query.</summary>
    public static DataExplorerSavedQueryUpdate NotFound() => new() { Missing = true };

    /// <summary>The stored version is not the expected one.</summary>
    public static DataExplorerSavedQueryUpdate Conflict(DataExplorerSavedQuery current) => new() { Query = current };
}

/// <summary>One page of saved queries.</summary>
/// <param name="Items">The queries of the page.</param>
/// <param name="Total">How many queries the filter lets through.</param>
public sealed record DataExplorerSavedQueryPage(List<DataExplorerSavedQuery> Items, int Total);

/// <summary>
/// Where the data explorer's saved queries are kept: memory, a JSON file or a database. The store holds records; the
/// service (<see cref="DataExplorerSavedQueryService"/>) decides who may see and change what. A store gets the caller's
/// precomputed visibility with every list, so a database store can filter and page in SQL.
/// </summary>
public interface IDataExplorerSavedQueryStore
{
    /// <summary><c>memory</c>, <c>json</c> or <c>database</c>.</summary>
    string Kind { get; }

    /// <summary>Completes once the store is usable (the file is read, the table exists).</summary>
    Task Ready { get; }

    /// <summary>The queries the filter lets through, ordered by name (case-insensitive), then <c>UpdatedAt</c> descending, one page.</summary>
    Task<DataExplorerSavedQueryPage> ListAsync(DataExplorerSavedQueryFilter filter, CancellationToken cancellationToken = default);

    /// <summary>The stored record, whoever may see it (the service decides).</summary>
    Task<DataExplorerSavedQuery?> GetAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>Stores a new query: a new id, version 1, both times now.</summary>
    Task<DataExplorerSavedQuery> CreateAsync(DataExplorerSavedQueryInput input, DataExplorerSavedQueryOwner owner, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the input's fields when the stored version is <paramref name="expectedVersion"/> (atomic: of two updates
    /// with the same version exactly one wins). The owner and creation time stay; the version grows by 1.
    /// </summary>
    Task<DataExplorerSavedQueryUpdate> UpdateAsync(string id, DataExplorerSavedQueryInput input, int expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>Deletes a query; <c>true</c> when it existed.</summary>
    Task<bool> DeleteAsync(string id, CancellationToken cancellationToken = default);

    /// <summary>How many queries the owner has.</summary>
    Task<int> CountByOwnerAsync(string ownerId, CancellationToken cancellationToken = default);
}

/// <summary>Helpers the stores share.</summary>
public static class DataExplorerSavedQueryRules
{
    /// <summary>The time in ISO 8601 UTC with milliseconds, as <c>Date.toISOString()</c> writes it.</summary>
    public static string Iso(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The list order: name (case-insensitive), then the last change first, then the id (a stable tie break).</summary>
    public static int Compare(DataExplorerSavedQuery a, DataExplorerSavedQuery b)
    {
        var byName = string.CompareOrdinal(a.Name.ToLowerInvariant(), b.Name.ToLowerInvariant());
        if (byName != 0) return byName < 0 ? -1 : 1;
        var byTime = string.CompareOrdinal(a.UpdatedAt, b.UpdatedAt);
        if (byTime != 0) return byTime < 0 ? 1 : -1;
        return Math.Sign(string.CompareOrdinal(a.Id, b.Id));
    }
}
