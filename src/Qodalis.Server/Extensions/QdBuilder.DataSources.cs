using Qodalis.Server.Abstractions.DataExplorer;

namespace Qodalis.Server.Extensions;

public partial class QdBuilder
{
    private readonly List<DataExplorerSourceType> _dataExplorerSourceTypes = [];
    private readonly object _sourceTypesLock = new();

    /// <summary>What the host sets about where the stored data explorer sources are kept.</summary>
    internal QdDataExplorerSourcesHostOptions DataExplorerSourcesOptions { get; } = new();

    /// <summary>
    /// Registers a data explorer source type: what a provider plugin brings so that sources made at run time (the Console, <c>data sources add</c>) can be opened on connections of its
    /// types. Throws when the id is taken.
    /// </summary>
    public QdBuilder AddDataExplorerSourceType(DataExplorerSourceType type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (string.IsNullOrEmpty(type.Type) || type.Create == null || type.ConnectionTypes == null || type.ConnectionTypes.Count == 0)
            throw new ArgumentException("a data explorer source type needs a type, ConnectionTypes and Create", nameof(type));
        lock (_sourceTypesLock)
        {
            if (_dataExplorerSourceTypes.Any(t => t.Type == type.Type)) throw new InvalidOperationException($"data explorer source type already registered: {type.Type}");
            _dataExplorerSourceTypes.Add(type);
        }
        HasDataExplorer = true;
        AddConsoleModule(Qodalis.Server.Models.QdConsoleModules.DataExplorer, typeof(QdBuilder).Assembly);
        return this;
    }

    /// <summary>The data explorer source types registered so far.</summary>
    public IReadOnlyList<DataExplorerSourceType> DataExplorerSourceTypes
    {
        get
        {
            lock (_sourceTypesLock) return [.. _dataExplorerSourceTypes];
        }
    }

    /// <summary>
    /// Sets where the stored data explorer sources are kept in code: a store of the host's own, or the file (default <c>&lt;data dir&gt;/data-explorer/sources.json</c>). A shared
    /// settings store (a database) keeps them itself. A record names a connection and holds no credential.
    /// </summary>
    public QdBuilder ConfigureDataExplorerSources(Action<QdDataExplorerSourcesHostOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(DataExplorerSourcesOptions);
        return this;
    }
}

/// <summary>What the host sets about the stored data explorer sources (<see cref="QdBuilder.ConfigureDataExplorerSources"/>).</summary>
public sealed class QdDataExplorerSourcesHostOptions
{
    /// <summary>A store of the host's own.</summary>
    public IDataExplorerSourceStore? Store { get; set; }

    /// <summary>The file of the JSON store.</summary>
    public string? File { get; set; }
}
